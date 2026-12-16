using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MihuBot.DB;
using MihuBot.Helpers;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Alerts;
using MihuBot.Molly.Api;
using MihuBot.Molly.Attestation;

namespace MihuBot.Tests.Molly;

/// <summary>
/// Hosts the real Molly endpoint over loopback HTTP.
/// </summary>
public sealed class MollyApiFixture : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"molly-api-tests-{Guid.NewGuid():N}.db");
    private readonly string _revocationCachePath = Path.Combine(Path.GetTempPath(), $"molly-api-tests-revocations-{Guid.NewGuid():N}.json");
    private WebApplication _app = null!;

    public HttpClient Client { get; private set; } = null!;

    public MollyService Service => _app.Services.GetRequiredService<MollyService>();

    public MollySealedIdTokens IdTokens { get; } = MollyTestKeys.CreateIdTokens();

    public MollyTransportKeyResponse TransportKey { get; private set; } = null!;

    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

    /// <summary>Off, so requests don't each wait; tests of the floor itself turn it on.</summary>
    public MollyResponseTimingFloor TimingFloor { get; } = new() { Enabled = false };

    /// <summary>Recovers the real entry id from the opaque token handed to the client.</summary>
    public Guid Unprotect([NotNull] string? protectedId)
    {
        Assert.True(IdTokens.TryUnprotect(protectedId, out Guid id, out _));
        return id;
    }

    public async Task InitializeAsync()
    {
        DatabaseSetupHelper.NotifyMigrationsCompleted();

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");

        // The app's appsettings.json ends up in the test output directory, so the host would otherwise
        // log to the console - including the exception behind the 500 that
        // WhenTheSizeLimitCannotBeSet_TheRequestFails deliberately provokes.
        builder.Logging.ClearProviders();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);

        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Molly:Enabled"] = "true",
        });

        // Test roots instead of Google's, and a revocation list that never touches the network.
        MollyAttestationRevocations revocations = MollyServiceFixture.CreateRevocations(_revocationCachePath);
        Assert.True(revocations.Apply("""{"entries":{}}"""u8, DateTimeOffset.UtcNow));
        builder.Services.AddSingleton(MollyTestPki.Instance.TrustAnchors);
        builder.Services.AddSingleton(revocations);

        builder.Services.AddPooledDbContextFactory<MollyDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));

        // Registered before AddMollyServices (which uses TryAddSingleton) so that the real app's
        // Discord Logger dependency isn't needed - without it alerts just aren't announced.
        builder.Services.AddSingleton(serviceProvider => new MollyService(
            serviceProvider.GetRequiredService<IDbContextFactory<MollyDbContext>>(),
            serviceProvider.GetRequiredService<ILogger<MollyService>>(),
            serviceProvider.GetRequiredService<MollyAttestationService>(),
            serviceProvider.GetRequiredService<IConfiguration>(),
            serviceProvider.GetRequiredService<MollyDatabaseKeys>(),
            discordLogger: null));

        // Instead of a MollyKeyStore, which would create its key directory.
        builder.Services.AddSingleton(new MollyDatabaseKeys(MollyTestKeys.DatabaseKeyBytes));
        builder.Services.AddSingleton(new MollyAttestationApps([MollyTestPki.App]));

        builder.Services.AddSingleton(_ => new MollyRequestProtector(MollyTestKeys.TransportPrivateKeyBytes, TimeProvider));
        builder.Services.AddSingleton(TimingFloor);
        builder.Services.AddMollyServices();

        _app = builder.Build();

        var dbFactory = _app.Services.GetRequiredService<IDbContextFactory<MollyDbContext>>();
        await using (MollyDbContext db = dbFactory.CreateDbContext())
        {
            await db.Database.MigrateAsync();
        }

        // Lets a test simulate a server that can't have its request body size limit set.
        _app.Use(async (context, next) =>
        {
            if (context.Request.Headers.ContainsKey(MollyApiTests.RemoveSizeLimitFeatureHeader))
            {
                context.Features.Set<IHttpMaxRequestBodySizeFeature>(null);
            }

            await next(context);
        });

        _app.MapGroup(MollyApiTests.Group).MapMollyApis();

        await _app.StartAsync();

        string address = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!
            .Addresses.First();

        Client = new HttpClient { BaseAddress = new Uri(address) };

        using var bootstrap = new MollyTestEnvelope();
        using var content = new ByteArrayContent(bootstrap.EncryptRequest("transport-key"));
        using HttpResponseMessage response = await Client.PostAsync(MollyApiTests.Group, content);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        JsonElement envelope = bootstrap.DecryptResponse(await response.Content.ReadAsByteArrayAsync());
        TransportKey = envelope.GetProperty("data").Deserialize<MollyTransportKeyResponse>()!;
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();

        try
        {
            File.Delete(_databasePath);
            File.Delete(_revocationCachePath);
        }
        catch { }
    }
}

public sealed class MollyApiTests : IClassFixture<MollyApiFixture>, IDisposable
{
    internal const string Group = "/api/molly";

    /// <summary>Makes the test host drop <see cref="IHttpMaxRequestBodySizeFeature"/> for a request.</summary>
    internal const string RemoveSizeLimitFeatureHeader = "X-Test-Remove-Size-Limit-Feature";

    private readonly MollyApiFixture _fixture;
    private readonly MollyTestEnvelope _envelope;

    public MollyApiTests(MollyApiFixture fixture)
    {
        _fixture = fixture;
        _envelope = new MollyTestEnvelope(fixture.TransportKey);
    }

    public void Dispose() => _envelope.Dispose();

    /// <summary>
    /// Each test uses its own X-Real-IP so that the shared host's rate limiter
    /// doesn't leak state between tests.
    /// </summary>
    private static string NewClientIp() => $"203.0.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}";

    private async Task<HttpResponseMessage> PostRawAsync(byte[] body, string? clientIp = null, string? extraHeader = null)
    {
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

        var request = new HttpRequestMessage(HttpMethod.Post, Group) { Content = content };
        request.Headers.TryAddWithoutValidation("X-Real-IP", clientIp ?? NewClientIp());

        if (extraHeader is not null)
        {
            request.Headers.TryAddWithoutValidation(extraHeader, "1");
        }

        return await _fixture.Client.SendAsync(request);
    }

    /// <summary>Sends an encrypted request and returns the decrypted response envelope.</summary>
    private async Task<JsonElement> PostAsync(string action, string? data = null, string? clientIp = null)
    {
        byte[] body = _envelope.EncryptRequest(action, data);

        HttpResponseMessage response = await PostRawAsync(body, clientIp);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return _envelope.DecryptResponse(await response.Content.ReadAsByteArrayAsync());
    }

    private static string Status(JsonElement response) => response.GetProperty("status").GetString()!;

    private static JsonElement Data(JsonElement response) => response.GetProperty("data");

    private static string LoginData(string keyHash) => $$"""{"keyHash":"{{keyHash}}"}""";

    /// <summary>The full client flow: an attested login bound to the exchange it's sealed in.</summary>
    /// <param name="registrationToken">Defaults to a fresh dashboard token; pass null to send none.</param>
    private async Task<JsonElement> AttestedLoginAsync(string keyHash, MollyTestDevice device, MollyTestProofOptions? options = null, MollyExchangeContext? signedExchange = null, string? registrationToken = "")
    {
        MollyExchangeContext exchange = _envelope.PrepareExchange();
        MollyAttestationProof proof = device.CreateProof(Convert.FromBase64String(keyHash), signedExchange ?? exchange, options);
        registrationToken = registrationToken == "" ? _fixture.Service.RegistrationTokens.IssueForDashboard().Token : registrationToken;
        string data = JsonSerializer.Serialize(new MollyLoginRequest { KeyHash = keyHash, Attestation = proof, RegistrationToken = registrationToken });

        JsonElement response = await PostAsync("login", data, NewClientIp());

        if (Status(response) == "ok")
        {
            MollyTestSessions.Remember(Data(response).GetProperty("id").GetString()!, Convert.FromBase64String(Data(response).GetProperty("serverHmac").GetString()!));
        }

        return response;
    }

    /// <summary>Proves <paramref name="session"/> in the next request's envelope, as an unlocked device does.</summary>
    private void ProveNextRequest(string session, string action) =>
        _envelope.NextProof = MollyTestSessions.ProvenExchange(session, action, _envelope.PrepareExchange()).SessionProof;

    private async Task<JsonElement> DashboardLoginAsync(string session, bool withProof = true)
    {
        if (withProof)
        {
            ProveNextRequest(session, "dashboard-login");
        }

        string data = JsonSerializer.Serialize(new MollyDashboardLoginRequest { Id = session });
        return await PostAsync("dashboard-login", data, NewClientIp());
    }

    private async Task<(string Id, string ServerHmac)> RegisterAsync()
    {
        JsonElement response = await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice());
        Assert.Equal("ok", Status(response));

        JsonElement data = Data(response);
        return (data.GetProperty("id").GetString()!, data.GetProperty("serverHmac").GetString()!);
    }

    [Fact]
    public async Task DashboardLogin_ReturnsTheDashboardUrl_WithALoginOnlyForOptedInDevices()
    {
        JsonElement login = await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice());
        Assert.Equal("ok", Status(login));
        string session = Data(login).GetProperty("id").GetString()!;
        await _fixture.Service.AssociateAsync(session, "dashboard device");
        Assert.Equal("invalid", Status(await DashboardLoginAsync(session, withProof: false)));

        JsonElement response = await DashboardLoginAsync(session);
        Assert.Equal("ok", Status(response));
        Uri url = new(Data(response).GetProperty("url").GetString()!);
        Assert.Equal(_fixture.Client.BaseAddress!.Authority, url.Authority);
        Assert.Equal("/molly", url.AbsolutePath);
        Assert.Empty(url.Query);
        Assert.False(Data(response).TryGetProperty("expiresAt", out _));

        Guid id = _fixture.Unprotect(session);
        await _fixture.Service.SetDashboardLoginAllowedAsync(id, true);
        response = await DashboardLoginAsync(session);
        Assert.Equal("ok", Status(response));
        url = new(Data(response).GetProperty("url").GetString()!);
        Assert.Equal(_fixture.Client.BaseAddress!.Authority, url.Authority);
        Assert.Equal("/molly", url.AbsolutePath);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query);
        Assert.True(await _fixture.Service.TryDashboardLoginAsync(query["login"].ToString()));

        // The proof only holds within the exchange it was made for.
        Assert.Equal("invalid", Status(await DashboardLoginAsync(session, withProof: false)));
        _envelope.NextProof = MollyTestSessions.ProvenExchange(session, "dashboard-login").SessionProof;
        Assert.Equal("invalid", Status(await PostAsync("dashboard-login", JsonSerializer.Serialize(new MollyDashboardLoginRequest { Id = session }))));

        await _fixture.Service.SetLockRequestedAsync(id, true);
        response = await DashboardLoginAsync(session, withProof: false);
        Assert.Equal("command", Status(response));
        Assert.Equal("lock", Data(response).GetProperty("command").GetString());
        Assert.False(Data(response).TryGetProperty("url", out _));

        Assert.Equal("invalid", Status(await PostAsync("dashboard-login", """{"id":"invalid"}""")));
        Assert.Equal("invalid", Status(await PostAsync("dashboard-login")));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task Responses_ApplyRandomizedTimingFloor(HttpStatusCode expectedStatus)
    {
        byte[] body = expectedStatus == HttpStatusCode.OK ? _envelope.EncryptRequest("unknown") : new byte[8];
        _fixture.TimingFloor.Enabled = true;

        try
        {
            long start = Stopwatch.GetTimestamp();

            using HttpResponseMessage response = await PostRawAsync(body);
            TimeSpan elapsed = Stopwatch.GetElapsedTime(start);

            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.True(elapsed >= TimeSpan.FromMilliseconds(10), $"Response arrived after {elapsed.TotalMilliseconds} ms.");
        }
        finally
        {
            _fixture.TimingFloor.Enabled = false;
        }
    }

    [Fact]
    public async Task Login_ReturnsOpaqueTokenAndBase64ServerHmac()
    {
        (string id, string serverHmac) = await RegisterAsync();

        // The database id is never sent to the client, only a token it can hand back.
        Assert.False(Guid.TryParse(id, out _));
        Assert.True(_fixture.IdTokens.TryUnprotect(id, out Guid entryId, out _));
        Assert.NotEqual(Guid.Empty, entryId);

        Assert.Equal(64, Convert.FromBase64String(serverHmac).Length);
    }

    [Fact]
    public async Task Request_SealedToADifferentServerKey_IsBadRequest()
    {
        using var wrongKey = new MollyTestEnvelope(MollyTestKeys.OtherTransportPublicKeyBytes);
        byte[] body = wrongKey.EncryptRequest("login", LoginData(MollyTestKeys.NewKeyHash()));
        MollyTestEnvelope.MaskRequestBody(body);
        MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(_fixture.TransportKey.PublicKey)).CopyTo(body, 0);
        MollyTestEnvelope.MaskRequestBody(body);

        HttpResponseMessage response = await PostRawAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Request_ThatIsNotEvenAnEnvelope_IsBadRequest()
    {
        HttpResponseMessage response = await PostRawAsync(new byte[8]);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Request_WithAStaleTimestamp_IsBadRequest()
    {
        long stale = MollyTestEnvelope.Now() - (long)MollyRequestProtector.TimestampTolerance.TotalSeconds - 30;
        byte[] body = _envelope.EncryptRequest("login", LoginData(MollyTestKeys.NewKeyHash()), timestamp: stale);

        HttpResponseMessage response = await PostRawAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Request_WithAFutureTimestamp_IsBadRequest()
    {
        long future = MollyTestEnvelope.Now() + (long)MollyRequestProtector.TimestampTolerance.TotalSeconds + 30;
        byte[] body = _envelope.EncryptRequest("login", LoginData(MollyTestKeys.NewKeyHash()), timestamp: future);

        HttpResponseMessage response = await PostRawAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Request_WithAReplayedNonce_IsBadRequest()
    {
        string nonce = MollyTestEnvelope.NewNonce();

        // First use is accepted. A byte-for-byte replay reuses the recorded nonce, which is rejected.
        byte[] first = _envelope.EncryptRequest("ping", $$"""{"id":"{{Guid.NewGuid()}}"}""", nonce);
        Assert.Equal(HttpStatusCode.OK, (await PostRawAsync(first)).StatusCode);

        byte[] replay = _envelope.EncryptRequest("ping", $$"""{"id":"{{Guid.NewGuid()}}"}""", nonce);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRawAsync(replay)).StatusCode);
    }

    [Fact]
    public async Task Request_WithALowOrderEphemeralKey_IsBadRequestNotServerError()
    {
        // An all-zero ephemeral key forces an all-zero ECDH agreement, which the platform throws on.
        // The endpoint must translate that to a rejection, never a 500.
        byte[] body = _envelope.EncryptRequest("ping");
        MollyTestEnvelope.MaskRequestBody(body);
        body.AsSpan(16, 32).Clear();
        MollyTestEnvelope.MaskRequestBody(body);

        HttpResponseMessage response = await PostRawAsync(body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TransportKey_IsAuthenticatedAndCannotCarryApplicationRequests()
    {
        using var bootstrap = new MollyTestEnvelope();
        using HttpResponseMessage response = await PostRawAsync(bootstrap.EncryptRequest("transport-key"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        JsonElement envelope = bootstrap.DecryptResponse(await response.Content.ReadAsByteArrayAsync());
        Assert.Equal("ok", Status(envelope));
        MollyTransportKeyResponse key = Data(envelope).Deserialize<MollyTransportKeyResponse>()!;
        Assert.NotEqual(Convert.ToBase64String(MollyTestKeys.TransportPublicKeyBytes), key.PublicKey);
        Assert.Equal(MollyHybridKem.PublicKeyLength, Convert.FromBase64String(key.PublicKey).Length);
        Assert.InRange(key.ExpiresAt, MollyTestEnvelope.Now() + 29 * 60, MollyTestEnvelope.Now() + 30 * 60);
        // Sealed to the newest identity, which the client therefore already pins.
        Assert.Null(key.DiscoveryBundle);
        Assert.Equal(2, Data(envelope).EnumerateObject().Count());

        using HttpResponseMessage rejected = await PostRawAsync(bootstrap.EncryptRequest("login", LoginData(MollyTestKeys.NewKeyHash())));
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    }

    [Fact]
    public async Task DiscoveryKey_ReturnsTheIdentityBundle_OnlyReadableWithItsDigest()
    {
        byte[] bundle = MollyTestKeys.TransportPublicKeyBytes;
        string keyId = Base64Url.EncodeToString(MollyTestEnvelope.GetRecipientKeyId(bundle));

        using HttpResponseMessage response = await GetDiscoveryKeyAsync($"?id={keyId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);

        using (CascadeAead aead = CascadeAead.DeriveFrom(SHA512.HashData(bundle), salt: default, "MihuBot.Molly.DiscoveryBundle.v1"u8))
        {
            Assert.True(aead.TryDecrypt(await response.Content.ReadAsByteArrayAsync(), out byte[]? decrypted));
            Assert.Equal(bundle, decrypted);
        }

        string rotatingKeyId = Base64Url.EncodeToString(MollyTestEnvelope.GetRecipientKeyId(Convert.FromBase64String(_fixture.TransportKey.PublicKey)));

        foreach (string query in new[] { "", "?id=", $"?id={rotatingKeyId}", $"?id={keyId}A", $"?id={keyId[..^1]}", $"?id={Convert.ToBase64String(MollyTestEnvelope.GetRecipientKeyId(bundle))}" })
        {
            using HttpResponseMessage notFound = await GetDiscoveryKeyAsync(query);
            Assert.Equal(HttpStatusCode.NotFound, notFound.StatusCode);
        }
    }

    private async Task<HttpResponseMessage> GetDiscoveryKeyAsync(string query)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"{Group}/discovery-key{query}");
        request.Headers.TryAddWithoutValidation("X-Real-IP", NewClientIp());
        return await _fixture.Client.SendAsync(request);
    }

    [Fact]
    public async Task Responses_KeepClientsOnTheLatestTransportKey_WithoutRepeatingDiscovery()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var fixture = new MollyApiFixture { TimeProvider = time };
        await fixture.InitializeAsync();

        try
        {
            MollyTransportKeyResponse key = fixture.TransportKey;

            for (int i = 0; i < 6; i++)
            {
                bool expectsUpdate = i % 2 == 0;

                if (expectsUpdate)
                {
                    time.Advance(TimeSpan.FromSeconds(30));
                }

                using var client = new MollyTestEnvelope(key);
                using var content = new ByteArrayContent(client.EncryptRequest("unknown", timestamp: time.GetUtcNow().ToUnixTimeSeconds()));
                using HttpResponseMessage response = await fixture.Client.PostAsync(Group, content);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                JsonElement envelope = client.DecryptResponse(await response.Content.ReadAsByteArrayAsync());
                Assert.Equal("invalid", Status(envelope));
                Assert.Equal(expectsUpdate, envelope.TryGetProperty("transportKey", out JsonElement update));

                if (expectsUpdate)
                {
                    MollyTransportKeyResponse next = update.Deserialize<MollyTransportKeyResponse>()!;
                    Assert.NotEqual(key.PublicKey, next.PublicKey);
                    key = next;
                }
            }
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    [Fact]
    public async Task UnknownAction_ReturnsInvalidStatus()
    {
        JsonElement response = await PostAsync("teleport", "{}");

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task Associate_WithoutAnIdentity_ReturnsInvalid()
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("associate", $$"""{"id":"{{id}}","nickname":"api-user"}""");

        Assert.Equal("invalid", Status(response));
        Assert.DoesNotContain(await _fixture.Service.GetRegisteredUsersAsync(), u => u.Id == _fixture.Unprotect(id));
    }

    [Fact]
    public async Task Associate_ReportsTheIdentityBinding()
    {
        (string id, _) = await RegisterAsync();
        using var identity = new MollyTestIdentity();
        using var other = new MollyTestIdentity();

        Assert.Equal("bound", Data(await AssociateAsync(id, identity)).GetProperty("identity").GetString());
        Assert.Equal("bound", Data(await AssociateAsync(id, identity)).GetProperty("identity").GetString());
        Assert.Equal("cooldown", Data(await AssociateAsync(id, other)).GetProperty("identity").GetString());
        Assert.Equal("invalid", Status(await AssociateAsync(id, identity, corruptMac: true, expectedStatus: "invalid")));
    }

    /// <summary>Associates the session through the wire, asking to bind its entry to <paramref name="identity"/>.</summary>
    private async Task<JsonElement> AssociateAsync(string session, MollyTestIdentity identity, bool corruptMac = false, string nickname = "api-user", string expectedStatus = "ok")
    {
        MollyExchangeContext exchange = _envelope.PrepareExchange();
        MollyAssociateIdentity proof = MollyShareTestClient.CreateIdentityProof(identity, exchange, Convert.FromBase64String(_fixture.TransportKey.PublicKey));

        if (corruptMac)
        {
            proof.Mac = Convert.ToBase64String(new byte[64]);
        }

        _envelope.NextProof = MollyTestSessions.ProvenExchange(session, "associate", exchange).SessionProof;
        JsonElement response = await PostAsync("associate", JsonSerializer.Serialize(new MollyAssociateRequest { Id = session, Nickname = nickname, Identity = proof }));
        Assert.Equal(expectedStatus, Status(response));
        return response;
    }

    [Fact]
    public async Task Associate_TooLongNickname_ReturnsInvalid()
    {
        (string id, _) = await RegisterAsync();
        using var identity = new MollyTestIdentity();

        await AssociateAsync(id, identity, nickname: new string('a', MollyService.MaxNicknameLengthInBytes + 1), expectedStatus: "invalid");
    }

    [Fact]
    public async Task Ping_ReturnsPong()
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");

        Assert.Equal("ok", Status(response));
        Assert.Equal("pong", Data(response).GetProperty("response").GetString());
    }

    [Fact]
    public async Task Ping_CarriesOptionalDeviceStatus()
    {
        (string id, _) = await RegisterAsync();
        using var identity = new MollyTestIdentity();

        await AssociateAsync(id, identity, nickname: "version-test");

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}","batteryLevel":73,"locationEnabled":false,"appVersion":"1.2.3-beta.4"}""");

        Assert.Equal("ok", Status(response));
        Assert.Equal("pong", Data(response).GetProperty("response").GetString());

        MollyUserInfo user = Assert.Single(await _fixture.Service.GetRegisteredUsersAsync(), u => u.Id == _fixture.Unprotect(id));
        Assert.Equal(73, user.BatteryLevel);
        Assert.False(user.LocationEnabled);
        Assert.Equal("1.2.3-beta.4", user.AppVersion);
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"appVersion\":null")]
    public async Task Ping_WithoutAppVersion_PreservesLastReportedVersion(string versionProperty)
    {
        (string id, _) = await RegisterAsync();
        using var identity = new MollyTestIdentity();
        await AssociateAsync(id, identity, nickname: "version-test");
        await PostAsync("ping", $$"""{"id":"{{id}}","appVersion":"1.2.3"}""");

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"{{versionProperty}}}""");

        Assert.Equal("ok", Status(response));
        MollyUserInfo user = Assert.Single(await _fixture.Service.GetRegisteredUsersAsync(), u => u.Id == _fixture.Unprotect(id));
        Assert.Equal("1.2.3", user.AppVersion);
    }

    [Fact]
    public async Task Ping_WithNonStringAppVersion_ReturnsInvalid()
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}","appVersion":123}""");

        Assert.Equal("invalid", Status(response));
    }

    [Theory]
    [InlineData("12345678901234567890123456789012345")]
    [InlineData("1.0 beta")]
    [InlineData("1.0+build")]
    [InlineData("1.0\u00e9")]
    public async Task Ping_WithInvalidAppVersion_ReturnsInvalid(string version)
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}","appVersion":{{JsonSerializer.Serialize(version)}}}""");

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task Ping_WithAnOutOfRangeBatteryLevel_ReturnsInvalid()
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}","batteryLevel":101}""");

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task Ping_UnknownToken_ReturnsInvalid()
    {
        // A raw guid isn't a token this process issued, so it's rejected before any lookup.
        JsonElement response = await PostAsync("ping", $$"""{"id":"{{Guid.NewGuid()}}"}""");

        Assert.Equal("invalid", Status(response));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"keyHash":null}""")]
    [InlineData("[]")]
    [InlineData("123")]
    [InlineData("\"string\"")]
    public async Task Login_InvalidData_ReturnsInvalid(string data)
    {
        JsonElement response = await PostAsync("login", data);

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task OversizedBody_IsRejectedByTheServer()
    {
        byte[] body = _envelope.EncryptRequest("login", LoginData(new string('A', MollyServiceExtensions.MaxRequestBodyLength + 1)));

        HttpResponseMessage response = await PostRawAsync(body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    [Theory]
    [InlineData(0, HttpStatusCode.OK)]
    [InlineData(1, HttpStatusCode.RequestEntityTooLarge)]
    public async Task Padding_CountsTowardTheRequestSizeLimit(int bytesOverTheLimit, HttpStatusCode expectedStatus)
    {
        int bodyLength = MollyServiceExtensions.MaxRequestBodyLength + bytesOverTheLimit;

        // The 16-bit padding length can't fill the whole limit, so most of it is an ignored JSON property.
        int fillerLength = bodyLength - 1024 - _envelope.Encrypt(MollyTestEnvelope.RequestJson("ping", """{"filler":""}""")).Length;
        string json = MollyTestEnvelope.RequestJson("ping", $$"""{"filler":"{{new string('a', fillerLength)}}"}""");
        int paddingLength = bodyLength - _envelope.Encrypt(json).Length;
        byte[] body = _envelope.Encrypt(json, paddingLength);
        Assert.Equal(bodyLength, body.Length);

        using HttpResponseMessage response = await PostRawAsync(body);
        Assert.Equal(expectedStatus, response.StatusCode);
        if (expectedStatus == HttpStatusCode.OK)
        {
            Assert.Equal("ok", Status(_envelope.DecryptResponse(await response.Content.ReadAsByteArrayAsync())));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task MalformedPadding_IsBadRequest(int plaintextLength)
    {
        byte[] plaintext = new byte[plaintextLength];
        plaintext.AsSpan().Fill(0xFF);
        using HttpResponseMessage response = await PostRawAsync(_envelope.EncryptRawPlaintext(plaintext));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ShareResponses_ArePaddedToSizeClasses_SmallOnesLikePings()
    {
        (string ownerSession, _) = await RegisterAsync();
        (string recipientSession, _) = await RegisterAsync();
        (string trusteeSession, _) = await RegisterAsync();
        using var owner = new MollyTestIdentity();
        using var recipient = new MollyTestIdentity();
        using var trustee = new MollyTestIdentity();
        byte[] unknownEntry = RandomNumberGenerator.GetBytes(16);

        async Task<(int Length, JsonElement Response)> ShareAsync(string session, string action, byte[] body)
        {
            MollyExchangeContext exchange = _envelope.PrepareExchange();
            _envelope.NextProof = MollyTestSessions.ProvenExchange(session, action, exchange).SessionProof;
            MollyShareRequest request = new() { Id = session, Body = Convert.ToBase64String(body) };
            using HttpResponseMessage response = await PostRawAsync(_envelope.EncryptRequest(action, JsonSerializer.Serialize(request)));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            byte[] bytes = await response.Content.ReadAsByteArrayAsync();
            return (bytes.Length, _envelope.DecryptResponse(bytes));
        }

        static string Result(JsonElement response) => Data(response).GetProperty("result").GetString()!;

        static int Buckets(int count) => CascadeAead.OverheadInBytes + (count * MollyRequestProtector.PaddingBucketLength);

        static void AssertSizeClass(int size, int length) => Assert.InRange(length, size, size + MollyRequestProtector.MaxRandomPaddingLength);

        // The size class of every small response, pings included.
        const int Small = CascadeAead.OverheadInBytes + 2 + MollyRequestProtector.SmallPaddedDataLength;

        using (HttpResponseMessage pong = await PostRawAsync(_envelope.EncryptRequest("ping", $$"""{"id":"{{ownerSession}}"}""")))
        {
            AssertSizeClass(Small, (await pong.Content.ReadAsByteArrayAsync()).Length);
        }

        // Before binding, nothing is performed.
        (int length, JsonElement response) = await ShareAsync(ownerSession, "share-reserve", []);
        Assert.Equal("unbound", Result(response));
        AssertSizeClass(Small, length);

        await AssociateAsync(ownerSession, owner);
        await AssociateAsync(recipientSession, recipient);
        await AssociateAsync(trusteeSession, trustee);

        (length, response) = await ShareAsync(ownerSession, "share-reserve", []);
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Small, length);
        var share = new MollyTestShare(owner, recipient, [trustee], 1, entry: Convert.FromBase64String(Data(response).GetProperty("entryId").GetString()!));

        (length, response) = await ShareAsync(recipientSession, "share-get", share.Entry);
        Assert.Equal("not-found", Result(response));
        AssertSizeClass(Small, length);

        (length, response) = await ShareAsync(ownerSession, "share-create", share.CreateBody());
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Small, length);

        (length, response) = await ShareAsync(recipientSession, "share-get", share.Entry);
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Buckets(5), length);

        (length, response) = await ShareAsync(recipientSession, "share-get", unknownEntry);
        Assert.Equal("not-found", Result(response));
        AssertSizeClass(Small, length);

        (length, response) = await ShareAsync("invalid-session", "share-get", share.Entry);
        Assert.Equal("invalid", Status(response));
        AssertSizeClass(Small, length);

        (length, response) = await ShareAsync(recipientSession, "share-start", share.StartBody());
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Small, length);

        // A trustee request carries its sealed package.
        (length, response) = await ShareAsync(trusteeSession, "share-sync", []);
        long startedAt = Assert.Single(Data(response).GetProperty("trusteeRequests").EnumerateArray()).GetProperty("startedAt").GetInt64();
        AssertSizeClass(Buckets(1), length);

        (length, response) = await ShareAsync(trusteeSession, "share-approve", share.ApproveBody(0, startedAt));
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Small, length);

        (length, response) = await ShareAsync(recipientSession, "share-fetch", share.Entry);
        Assert.Equal("ok", Result(response));
        AssertSizeClass(Buckets(6), length);

        (length, response) = await ShareAsync(ownerSession, "share-delete", unknownEntry);
        Assert.Equal("not-found", Result(response));
        AssertSizeClass(Small, length);

        // Pings of the bound entry carry the update hint, the same one its sync reports.
        JsonElement ping = await PostAsync("ping", $$"""{"id":"{{recipientSession}}"}""");
        long updatedAt = Data(ping).GetProperty("shareUpdatedAt").GetInt64();
        Assert.True(updatedAt > 0);

        (length, response) = await ShareAsync(recipientSession, "share-sync", []);
        Assert.Equal(updatedAt, Data(response).GetProperty("updatedAt").GetInt64());
        AssertSizeClass(Small, length);
    }

    [Fact]
    public async Task Ping_OmitsTheShareUpdateHintUntilBound()
    {
        (string id, _) = await RegisterAsync();

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");
        Assert.False(Data(response).TryGetProperty("shareUpdatedAt", out _));

        using var identity = new MollyTestIdentity();
        await AssociateAsync(id, identity);

        response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");
        Assert.Equal(0, Data(response).GetProperty("shareUpdatedAt").GetInt64());
    }

    [Fact]
    public async Task BodyAtTheSizeLimit_IsStillProcessed()
    {
        // Comfortably under the limit, but far larger than a real request's key hash.
        JsonElement response = await PostAsync("login", LoginData(new string('A', 4_000)));

        // The key hash is too long to be valid, but the body was read and decrypted.
        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task Login_WithoutAttestation_ReleasesNothing()
    {
        string token = _fixture.Service.RegistrationTokens.IssueForDashboard().Token;
        JsonElement response = await PostAsync("login", $$"""{"keyHash":"{{MollyTestKeys.NewKeyHash()}}","registrationToken":"{{token}}"}""");

        Assert.Equal("invalid", Status(response));
        Assert.False(response.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task Login_OfAnUnknownKeyHashWithoutAToken_IsUnregistered()
    {
        JsonElement response = await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice(), registrationToken: null);

        Assert.Equal("unregistered", Status(response));
        Assert.False(response.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task RegistrationToken_IsIssuedToASessionAndRegistersAnotherDevice()
    {
        (string id, _) = await RegisterAsync();

        // A copied session id alone can't hand out registrations.
        Assert.Equal("invalid", Status(await PostAsync("registration-token", $$"""{"id":"{{id}}"}""")));

        ProveNextRequest(id, "registration-token");
        JsonElement response = await PostAsync("registration-token", $$"""{"id":"{{id}}"}""");
        Assert.Equal("ok", Status(response));

        string token = Data(response).GetProperty("token").GetString()!;
        long expiresAt = Data(response).GetProperty("expiresAt").GetInt64();
        Assert.InRange(expiresAt - DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 86_000, 86_400);

        Assert.Equal("ok", Status(await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice(), registrationToken: token)));
        Assert.Equal("unregistered", Status(await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice(), registrationToken: token)));
    }

    [Fact]
    public async Task AttestedLogin_EnrollsAndThenLogsIn()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        var device = new MollyTestDevice();

        JsonElement first = await AttestedLoginAsync(keyHash, device);
        JsonElement second = await AttestedLoginAsync(keyHash, device, new MollyTestProofOptions { IncludeEnrollmentEvidence = false });

        Assert.Equal("ok", Status(first));
        Assert.Equal("ok", Status(second));
        Assert.Equal(Data(first).GetProperty("serverHmac").GetString(), Data(second).GetProperty("serverHmac").GetString());
    }

    [Fact]
    public async Task AttestedLogin_BoundToAnotherExchange_IsRejected()
    {
        // A proof can't be moved into an exchange whose response someone else can decrypt.
        JsonElement response = await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), new MollyTestDevice(), signedExchange: MollyTestDevice.NewExchange());

        // Retryable for the client, as a transport-level retry re-sealing a signed request would end up here too.
        Assert.Equal("invalid", Status(response));
        Assert.False(response.TryGetProperty("data", out _));
    }

    [Fact]
    public async Task WhenTheSizeLimitCannotBeSet_TheRequestFails()
    {
        byte[] body = _envelope.EncryptRequest("login", LoginData(MollyTestKeys.NewKeyHash()));

        // Rather than reading an unbounded body into memory, the endpoint has to fail closed.
        HttpResponseMessage response = await PostRawAsync(body, extraHeader: RemoveSizeLimitFeatureHeader);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task LockedEntryLogin_LooksExactlyLikeAWrongPassphrase()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        var device = new MollyTestDevice();
        JsonElement registered = await AttestedLoginAsync(keyHash, device);
        Assert.Equal("ok", Status(registered));

        await _fixture.Service.SetLockRequestedAsync(_fixture.Unprotect(Data(registered).GetProperty("id").GetString()), lockRequested: true);

        JsonElement locked = await AttestedLoginAsync(keyHash, device, registrationToken: null);
        JsonElement wrongPassphrase = await AttestedLoginAsync(MollyTestKeys.NewKeyHash(), device, registrationToken: null);

        foreach (JsonElement response in (JsonElement[])[locked, wrongPassphrase])
        {
            Assert.Equal("unregistered", Status(response));
            Assert.False(response.TryGetProperty("data", out _));
        }

        Assert.Equal(PropertyNames(wrongPassphrase), PropertyNames(locked));

        static string[] PropertyNames(JsonElement response) => [.. response.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task LockedEntry_ReceivesLockCommandInsteadOfSecrets()
    {
        (string id, _) = await RegisterAsync();

        await _fixture.Service.SetLockRequestedAsync(_fixture.Unprotect(id), lockRequested: true);

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");

        Assert.Equal("command", Status(response));
        Assert.Equal("lock", Data(response).GetProperty("command").GetString());
    }

    [Fact]
    public async Task WipedEntry_ReceivesWipeCommand()
    {
        (string id, _) = await RegisterAsync();

        await _fixture.Service.RequestWipeAsync(_fixture.Unprotect(id));

        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");
        JsonElement data = Data(response);

        Assert.Equal("wipe", data.GetProperty("command").GetString());
        Assert.False(data.TryGetProperty("serverHmac", out _));
    }

    [Fact]
    public async Task DeletedEntry_ReceivesWipeCommand()
    {
        (string id, _) = await RegisterAsync();

        await _fixture.Service.DeleteEntryAsync(_fixture.Unprotect(id));

        // The token still decrypts, but the entry is gone and its data is unrecoverable, so the
        // device is told to wipe instead of getting a bare "invalid".
        JsonElement response = await PostAsync("ping", $$"""{"id":"{{id}}"}""");

        Assert.Equal("command", Status(response));
        Assert.Equal("wipe", Data(response).GetProperty("command").GetString());
    }

    [Fact]
    public async Task ExcessiveRequests_AreRateLimitedWithRetryAfter()
    {
        string clientIp = NewClientIp();

        HttpResponseMessage? limited = null;

        for (int i = 0; i < 60 && limited is null; i++)
        {
            byte[] body = _envelope.EncryptRequest("ping", $$"""{"id":"{{Guid.NewGuid()}}"}""");
            HttpResponseMessage response = await PostRawAsync(body, clientIp);

            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                limited = response;
            }
        }

        Assert.NotNull(limited);
        Assert.NotNull(limited.Headers.RetryAfter);
    }

    [Fact]
    public async Task Alert_IsAccepted()
    {
        (string id, _) = await RegisterAsync();

        string data = $$$"""{"id":"{{{id}}}","type":"location","data":{"latitude":1.5,"longitude":2.5}}""";

        JsonElement response = await PostAsync("alert", data);

        Assert.Equal("ok", Status(response));

        MollyAlertInfo alert = Assert.Single(
            await _fixture.Service.GetRecentAlertsAsync(),
            a => a.EntryId == _fixture.Unprotect(id));

        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.Equal("1.5, 2.5", alert.Summary);
    }

    [Fact]
    public async Task Alert_WithAnUnknownToken_ReturnsInvalid()
    {
        JsonElement response = await PostAsync("alert", $$"""{"id":"{{Guid.NewGuid()}}"}""");

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task Alert_ThatIsTooLarge_ReturnsInvalid()
    {
        (string id, _) = await RegisterAsync();

        // Under the 8 KB request limit, but over the alert specific one.
        string data = $$"""{"id":"{{id}}","data":"{{new string('a', MollyService.MaxAlertLength)}}"}""";

        JsonElement response = await PostAsync("alert", data);

        Assert.Equal("invalid", Status(response));
    }

    [Fact]
    public async Task GetRequests_AreNotRouted()
    {
        HttpResponseMessage response = await _fixture.Client.GetAsync(Group);

        Assert.Contains(response.StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }
}
