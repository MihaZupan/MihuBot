using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using MihuBot.DB;
using MihuBot.Molly;
using MihuBot.Molly.Alerts;

namespace MihuBot.Tests.Molly;

public sealed class MollyAlertTests : IClassFixture<MollyServiceFixture>
{
    private readonly MollyServiceFixture _fixture;
    private MollyService Molly => _fixture.Service;

    public MollyAlertTests(MollyServiceFixture fixture) => _fixture = fixture;

    private static byte[] Payload(string json) => Encoding.UTF8.GetBytes(json);

    /// <summary>A well formed location alert, as the app would send it.</summary>
    private static byte[] LocationPayload(string id, double latitude = 51.5007, double longitude = -0.1246) =>
        Payload($$$"""{"id":"{{{id}}}","type":"location","data":{"latitude":{{{latitude}}},"longitude":{{{longitude}}}}}""");

    private async Task<(string Token, Guid Id)> RegisterAsync(string nickname = "alert-user")
    {
        MollyLoginResult login = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash());
        await Molly.AssociateAsync(login.ProtectedId, $"{nickname}-{Guid.NewGuid():N}"[..32], default);

        Guid id = _fixture.Unprotect(login.ProtectedId);
        return (login.ProtectedId, id);
    }

    [Theory]
    [InlineData("locked")]
    [InlineData("wiped")]
    public async Task StatusAlert_IsStoredAndSummarisedOnTheDashboard(string status)
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload(
            $$$"""{"id":"{{{token}}}","type":"status","data":{"status":"{{{status}}}"}}""");

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, payload, default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Status, alert.Type);
        Assert.Equal(status, alert.Summary);
        Assert.Null(alert.MapUrl);
    }

    [Fact]
    public async Task StatusAlert_WithDetail_IncludesItInTheSummary()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload(
            $$$"""{"id":"{{{token}}}","type":"status","data":{"status":"battery","detail":"low"}}""");

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, payload, default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Status, alert.Type);
        Assert.Equal("battery - low", alert.Summary);
    }

    [Fact]
    public async Task StatusAlert_WithoutAStatus_IsStoredButNotSummarised()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload(
            $$$"""{"id":"{{{token}}}","type":"status","data":{"detail":"no status token"}}""");

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, payload, default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Status, alert.Type);
        Assert.Null(alert.Summary);
    }

    [Fact]
    public async Task LocationAlert_IsStoredAndSummarisedOnTheDashboard()
    {
        (string token, Guid id) = await RegisterAsync();

        MollyCommandResult result = await Molly.SubmitAlertAsync(token, LocationPayload(token, 12.5, 56.25), default);

        Assert.Equal(MollyResultStatus.Ok, result.Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.Equal("12.5, 56.25", alert.Summary);
    }

    [Fact]
    public async Task LocationAlert_IncludesAccuracyWhenReported()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload(
            $$$"""{"id":"{{{token}}}","type":"location","data":{"latitude":1,"longitude":2,"accuracy":7.5}}""");

        await Molly.SubmitAlertAsync(token, payload, default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal("1, 2 (±7.5m)", alert.Summary);
    }

    [Theory]
    [InlineData("location")]
    [InlineData("Location")]
    [InlineData("LOCATION")]
    public async Task AlertType_IsMatchedCaseInsensitively(string type)
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload(
            $$$"""{"id":"{{{token}}}","type":"{{{type}}}","data":{"latitude":1,"longitude":2}}""");

        await Molly.SubmitAlertAsync(token, payload, default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Location, alert.Type);
    }

    [Fact]
    public async Task LocationAlert_RoundsTheTextButKeepsTheLinkPrecise()
    {
        (string token, Guid id) = await RegisterAsync();

        // More decimals than any GPS actually resolves.
        const double Latitude = 51.50073456789;
        const double Longitude = -0.12345678901234;

        await Molly.SubmitAlertAsync(token, LocationPayload(token, Latitude, Longitude), default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);

        // The displayed text is rounded to five decimals, the map link keeps every digit.
        Assert.Equal("51.50073, -0.12346", alert.Summary);
        Assert.Contains($"mlat={Latitude.ToString(CultureInfo.InvariantCulture)}", alert.MapUrl);
        Assert.Contains($"mlon={Longitude.ToString(CultureInfo.InvariantCulture)}", alert.MapUrl);
    }

    [Fact]
    public async Task LocationAlert_LinksToAMap()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, LocationPayload(token, 51.5007, -0.1246), default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);

        Assert.NotNull(alert.MapUrl);
        Assert.StartsWith("https://www.openstreetmap.org/", alert.MapUrl);

        // Coordinates have to be invariant, not formatted for the server's locale.
        Assert.Contains("mlat=51.5007", alert.MapUrl);
        Assert.Contains("mlon=-0.1246", alert.MapUrl);
    }

    [Fact]
    public async Task LocationAlert_WithoutAnAlertType_HasNoMapLink()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, Payload($$"""{"id":"{{token}}","battery":15}"""), default);

        Assert.Null(Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id).MapUrl);
    }

    [Fact]
    public async Task MutedDevice_StillHasItsAlertsStored()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SetAlertsMutedAsync(id, muted: true);

        Assert.True((await _fixture.GetEntryAsync(id)).AlertsMuted);
        Assert.True(Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == id).AlertsMuted);

        MollyCommandResult result = await Molly.SubmitAlertAsync(token, LocationPayload(token), default);

        // Muting only silences the notification, the alert itself is kept.
        Assert.Equal(MollyResultStatus.Ok, result.Status);
        Assert.Equal(1, await _fixture.CountAlertsAsync(id));

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.NotNull(alert.MapUrl);
    }

    [Fact]
    public async Task Muting_CanBeUndone()
    {
        (_, Guid id) = await RegisterAsync();

        await Molly.SetAlertsMutedAsync(id, muted: true);
        await Molly.SetAlertsMutedAsync(id, muted: false);

        Assert.False((await _fixture.GetEntryAsync(id)).AlertsMuted);
    }

    [Fact]
    public async Task Muting_DoesNotAffectOtherDevices()
    {
        (_, Guid muted) = await RegisterAsync("muted");
        (_, Guid other) = await RegisterAsync("other");

        await Molly.SetAlertsMutedAsync(muted, muted: true);

        Assert.True((await _fixture.GetEntryAsync(muted)).AlertsMuted);
        Assert.False((await _fixture.GetEntryAsync(other)).AlertsMuted);
    }

    [Fact]
    public async Task Muting_IsAvailableForWipedDevices()
    {
        (_, Guid id) = await RegisterAsync();

        await Molly.RequestWipeAsync(id);
        await Molly.SetAlertsMutedAsync(id, muted: true);

        // A wiped device may well keep reporting, so silencing it has to stay possible.
        Assert.True((await _fixture.GetEntryAsync(id)).AlertsMuted);
    }

    [Fact]
    public async Task NewDevices_AreNotMuted()
    {
        (_, Guid id) = await RegisterAsync();

        Assert.False((await _fixture.GetEntryAsync(id)).AlertsMuted);
    }

    [Fact]
    public async Task Alert_DoesNotStoreTheSessionToken()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, LocationPayload(token), default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);

        Assert.DoesNotContain(token, alert.Payload);
        Assert.DoesNotContain("\"id\"", alert.Payload);

        // The rest of the payload survives untouched.
        Assert.Contains("latitude", alert.Payload);
        Assert.Equal(MollyAlertType.Location, alert.Type);
    }

    [Fact]
    public async Task Alert_KeepsUnknownPropertiesWhenStrippingTheId()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload($$"""{"id":"{{token}}","battery":15,"charging":true}""");

        await Molly.SubmitAlertAsync(token, payload, default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);

        Assert.DoesNotContain(token, alert.Payload);
        Assert.Contains("battery", alert.Payload);
        Assert.Contains("charging", alert.Payload);
    }

    [Fact]
    public async Task Alert_IsEncryptedAtRest()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, LocationPayload(token, 89.125, 179.5), default);

        byte[] stored = Assert.Single(await _fixture.GetRawAlertPayloadsAsync(id));

        Assert.False(stored.AsSpan().IndexOf("89.125"u8) >= 0, "The payload must not be stored unencrypted.");
    }

    [Theory]
    [InlineData("unknown-type")]
    [InlineData("")]
    public async Task Alert_WithAnUnrecognizedType_IsStoredButNotSummarised(string type)
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload($$$"""{"id":"{{{token}}}","type":"{{{type}}}","data":{"anything":true}}""");

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, payload, default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Unknown, alert.Type);
        Assert.Null(alert.Summary);
        Assert.Contains("anything", alert.Payload);
    }

    [Fact]
    public async Task Alert_WithNoTypeAtAll_IsStored()
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, Payload($$"""{"id":"{{token}}","battery":15}"""), default);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Unknown, alert.Type);
        Assert.Contains("battery", alert.Payload);
    }

    [Fact]
    public async Task Alert_ThatIsNotJson_IsStored()
    {
        (string token, Guid id) = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, Payload("not json at all"), default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Unknown, alert.Type);
    }

    [Theory]
    [InlineData(91, 0)]         // Latitude out of range.
    [InlineData(-91, 0)]
    [InlineData(0, 181)]        // Longitude out of range.
    [InlineData(0, -181)]
    public async Task LocationAlert_WithImpossibleCoordinates_IsStoredButNotReported(double latitude, double longitude)
    {
        (string token, Guid id) = await RegisterAsync();

        await Molly.SubmitAlertAsync(token, LocationPayload(token, latitude, longitude), default);

        // Still recorded, but not treated as a usable location.
        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.Null(alert.MapUrl);
        Assert.Equal(1, await _fixture.CountAlertsAsync(id));
    }

    [Fact]
    public async Task LocationAlert_WithTheWrongDataShape_IsStored()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] payload = Payload($$$"""{"id":"{{{token}}}","type":"location","data":"just a string"}""");

        Assert.Equal(MollyResultStatus.Ok, (await Molly.SubmitAlertAsync(token, payload, default)).Status);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.Null(alert.Summary);
    }

    [Fact]
    public async Task Alert_RefreshesLastSeen()
    {
        (string token, Guid id) = await RegisterAsync();

        await _fixture.SetLastSeenAsync(id, DateTime.UtcNow.AddDays(-5));

        await Molly.SubmitAlertAsync(token, LocationPayload(token), default);

        DateTime lastSeen = (await _fixture.GetEntryAsync(id)).LastSeenAt;

        Assert.InRange(lastSeen, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-a-token")]
    public async Task Alert_WithAnInvalidToken_IsRejected(string? token)
    {
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.SubmitAlertAsync(token, Payload("{}"), default)).Status);
    }

    [Fact]
    public async Task Alert_WithAnEmptyPayload_IsRejected()
    {
        (string token, _) = await RegisterAsync();

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.SubmitAlertAsync(token, default, default)).Status);
    }

    [Fact]
    public async Task Alert_ThatIsTooLarge_IsRejected()
    {
        (string token, Guid id) = await RegisterAsync();

        byte[] oversized = Payload($$"""{"id":"{{token}}","data":"{{new string('a', MollyService.MaxAlertLength)}}"}""");

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.SubmitAlertAsync(token, oversized, default)).Status);
        Assert.Equal(0, await _fixture.CountAlertsAsync(id));
    }

    [Fact]
    public async Task Alert_ForAnUnknownEntry_IsRejected()
    {
        string token = MollyTestKeys.CreateIdTokens(MollyTestKeys.OtherDatabaseKeyBytes).Protect(Guid.NewGuid(), DateTime.UtcNow);

        // A token issued under a different server key can't even be unprotected.
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.SubmitAlertAsync(token, Payload("{}"), default)).Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Alert_FromABlockedDevice_IsStillStored(bool wipe)
    {
        (string token, Guid id) = await RegisterAsync();

        if (wipe)
        {
            await Molly.RequestWipeAsync(id);
        }
        else
        {
            await Molly.SetLockRequestedAsync(id, lockRequested: true);
        }

        MollyCommandResult result = await Molly.SubmitAlertAsync(token, LocationPayload(token), default);

        // Knowing where a locked or wiped device is, is the whole point of the feature.
        Assert.Equal(wipe ? MollyCommand.Wipe : MollyCommand.Lock, result.Command);
        Assert.Equal(1, await _fixture.CountAlertsAsync(id));
    }

    [Fact]
    public async Task DeleteExcessAlerts_KeepsTheNewestHundredPerDevice()
    {
        (string noisyToken, Guid noisyId) = await RegisterAsync("noisy");
        (string quietToken, Guid quietId) = await RegisterAsync("quiet");

        for (int i = 0; i < 105; i++)
        {
            await Molly.SubmitAlertAsync(noisyToken, Payload($$"""{"id":"{{noisyToken}}","seq":{{i}}}"""), default);
        }

        await Molly.SubmitAlertAsync(quietToken, Payload($$"""{"id":"{{quietToken}}","seq":0}"""), default);

        await Molly.DeleteExcessAlertsAsync();

        Assert.Equal(100, await _fixture.CountAlertsAsync(noisyId));
        Assert.Equal(1, await _fixture.CountAlertsAsync(quietId));

        // The oldest ones went, not the newest.
        MollyAlertInfo[] remaining = await Molly.GetRecentAlertsAsync(limit: 200);
        string[] payloads = [.. remaining.Where(a => a.EntryId == noisyId).Select(a => a.Payload)];

        Assert.Contains(payloads, p => p.Contains("\"seq\":104"));
        Assert.DoesNotContain(payloads, p => p.Contains("\"seq\":0}"));
    }

    [Fact]
    public async Task DeleteExcessAlerts_LeavesDevicesUnderTheLimitAlone()
    {
        (string token, Guid id) = await RegisterAsync();

        for (int i = 0; i < 5; i++)
        {
            await Molly.SubmitAlertAsync(token, Payload($$"""{"id":"{{token}}","seq":{{i}}}"""), default);
        }

        await Molly.DeleteExcessAlertsAsync();

        Assert.Equal(5, await _fixture.CountAlertsAsync(id));
    }

    [Theory]
    [InlineData("status", 2881, true)]
    [InlineData("STATUS", 2881, true)]
    [InlineData("status", 2879, false)]
    [InlineData("status", 0, false)]
    [InlineData("location", 2881, false)]
    [InlineData("unknown", 2881, false)]
    public async Task DeleteExpiredStatusAlerts_OnlyDeletesStatusesOlderThanTwoDays(string type, int ageMinutes, bool deleted)
    {
        (string token, Guid id) = await RegisterAsync();
        await Molly.SubmitAlertAsync(token, Payload($$"""{"type":"{{type}}"}"""), default);

        await using MollyDbContext db = _fixture.DbFactory.CreateDbContext();
        DateTime createdAt = DateTime.UtcNow.AddMinutes(-ageMinutes);
        await db.Alerts.Where(a => a.EntryId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, createdAt));

        await Molly.DeleteExpiredStatusAlertsAsync();

        Assert.Equal(deleted ? 0 : 1, await _fixture.CountAlertsAsync(id));
        Assert.True(await _fixture.EntryExistsAsync(id));
    }

    [Fact]
    public async Task DeleteExpiredStatusAlerts_ProcessesAllBatchesAndPreservesUnreadableAlerts()
    {
        (string token, Guid id) = await RegisterAsync();
        await Molly.SubmitAlertAsync(token, LocationPayload(token), default);
        await Molly.SubmitAlertAsync(token, Payload("not json"), default);
        await Molly.SubmitAlertAsync(token, Payload("""{"type":"status"}"""), default);

        await using MollyDbContext db = _fixture.DbFactory.CreateDbContext();
        long corruptId = await db.Alerts.Where(a => a.EntryId == id).MaxAsync(a => a.Id);
        await db.Alerts.Where(a => a.Id == corruptId)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.EncryptedPayload, new byte[] { 1, 2, 3 }));

        for (int i = 0; i < 1005; i++)
        {
            await Molly.SubmitAlertAsync(token, Payload("""{"type":"status","data":{"status":"locked"}}"""), default);
        }

        DateTime createdAt = DateTime.UtcNow.AddDays(-3);
        await db.Alerts.Where(a => a.EntryId == id)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.CreatedAt, createdAt));
        long[] expectedIds = await db.Alerts.Where(a => a.EntryId == id && a.Id <= corruptId)
            .OrderBy(a => a.Id).Select(a => a.Id).ToArrayAsync();

        await Molly.DeleteExpiredStatusAlertsAsync();
        await Molly.DeleteExpiredStatusAlertsAsync();

        long[] remainingIds = await db.Alerts.Where(a => a.EntryId == id)
            .OrderBy(a => a.Id).Select(a => a.Id).ToArrayAsync();
        Assert.Equal(expectedIds, remainingIds);
    }

    [Fact]
    public async Task Alerts_AreDeletedWithTheirEntry()
    {
        MollyLoginResult login = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash());
        Guid id = _fixture.Unprotect(login.ProtectedId);

        await Molly.SubmitAlertAsync(login.ProtectedId, LocationPayload(login.ProtectedId!), default);
        Assert.Equal(1, await _fixture.CountAlertsAsync(id));

        // The entry never associated a nickname, so the cleanup drops it - and its alerts with it.
        await _fixture.SetLastSeenAsync(id, DateTime.UtcNow.AddDays(-30));
        await Molly.DeleteUnassociatedEntriesAsync();

        Assert.False(await _fixture.EntryExistsAsync(id));
        Assert.Equal(0, await _fixture.CountAlertsAsync(id));
    }

    [Fact]
    public async Task GetRecentAlerts_ReturnsTheNewestFirst()
    {
        (string token, Guid id) = await RegisterAsync();

        for (int i = 0; i < 3; i++)
        {
            await Molly.SubmitAlertAsync(token, Payload($$"""{"id":"{{token}}","seq":{{i}}}"""), default);
        }

        MollyAlertInfo[] alerts = [.. (await Molly.GetRecentAlertsAsync()).Where(a => a.EntryId == id)];

        Assert.Equal(3, alerts.Length);
        Assert.Contains("\"seq\":2", alerts[0].Payload);
    }

    [Fact]
    public async Task DeleteAlert_OnlyRemovesTheOneAlert()
    {
        (string token, Guid id) = await RegisterAsync();

        for (int i = 0; i < 3; i++)
        {
            await Molly.SubmitAlertAsync(token, Payload($$"""{"id":"{{token}}","seq":{{i}}}"""), default);
        }

        MollyAlertInfo[] alerts = [.. (await Molly.GetRecentAlertsAsync()).Where(a => a.EntryId == id)];

        await Molly.DeleteAlertAsync(alerts[1].Id);

        MollyAlertInfo[] remaining = [.. (await Molly.GetRecentAlertsAsync()).Where(a => a.EntryId == id)];

        Assert.Equal([alerts[0].Id, alerts[2].Id], remaining.Select(a => a.Id));
        Assert.True(await _fixture.EntryExistsAsync(id));
    }

    private static byte[] IntegrityPayload(string id, string check, string? detail = null, bool requestServerLock = false) =>
        Payload(detail is null
            ? $$$"""{"id":"{{{id}}}","type":"integrity","data":{"check":"{{{check}}}","requestServerLock":{{{(requestServerLock ? "true" : "false")}}}}}"""
            : $$$"""{"id":"{{{id}}}","type":"integrity","data":{"check":"{{{check}}}","detail":"{{{detail}}}","requestServerLock":{{{(requestServerLock ? "true" : "false")}}}}}""");

    [Theory]
    [InlineData("adb", false, false)]
    [InlineData("screen_lock_disabled", false, false)]
    [InlineData("adb", true, true)]
    [InlineData("screen_lock_disabled", true, true)]
    [InlineData("usb", false, true)]
    [InlineData("airplane_mode", false, true)]
    [InlineData("sim", true, true)]
    [InlineData("developer_mode", true, true)]
    public void IntegrityAlert_InfersMonitoredAreaFromCheckAndLockRequest(string check, bool requestServerLock, bool expected)
    {
        var alert = new MollyIntegrityAlert { Check = check, RequestServerLock = requestServerLock };

        Assert.Equal(expected, alert.IsInMonitoredArea);
    }

    [Fact]
    public async Task IntegrityAlert_WithoutServerLock_IsStoredAndDoesNotLockEntry()
    {
        (string token, Guid id) = await RegisterAsync();

        MollyCommandResult result = await Molly.SubmitAlertAsync(token, IntegrityPayload(token, "usb", "USB data connected", requestServerLock: false), default);

        Assert.Equal(MollyResultStatus.Ok, result.Status);
        Assert.Equal(MollyCommand.None, result.Command);
        Assert.False((await _fixture.GetEntryAsync(id)).LockRequested);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Integrity, alert.Type);
        Assert.Equal("usb - USB data connected", alert.Summary);
        Assert.Null(alert.MapUrl);
    }

    [Fact]
    public async Task IntegrityAlert_WithRequestServerLock_LocksEntryAndReturnsLockCommand()
    {
        (string token, Guid id) = await RegisterAsync();

        MollyCommandResult result = await Molly.SubmitAlertAsync(token, IntegrityPayload(token, "adb", "ADB enabled", requestServerLock: true), default);

        Assert.Equal(MollyResultStatus.Command, result.Status);
        Assert.Equal(MollyCommand.Lock, result.Command);
        Assert.True((await _fixture.GetEntryAsync(id)).LockRequested);

        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == id);
        Assert.Equal(MollyAlertType.Integrity, alert.Type);
        Assert.Equal("adb - ADB enabled (lock requested)", alert.Summary);
    }

    [Fact]
    public async Task IntegrityAlert_RateLimitsDebugNotificationsPerDevice_ExceptOnServerLockTransition()
    {
        (string token1, Guid id1) = await RegisterAsync("integrity-1");
        (string token2, _) = await RegisterAsync("integrity-2");

        List<string> messages = [];
        Func<string, Task>? previousSink = Molly.DebugNotificationSink;

        Molly.DebugNotificationSink = msg =>
        {
            lock (messages)
            {
                messages.Add(msg);
            }

            return Task.CompletedTask;
        };

        try
        {
            // Initial allowance of 5 notifications per device.
            for (int i = 0; i < MollyService.IntegrityDebugNotificationBurst; i++)
            {
                await Molly.SubmitAlertAsync(token1, IntegrityPayload(token1, "usb", requestServerLock: false), default);
                await Molly.WaitForPendingAlertsAsync();
            }

            Assert.Equal(MollyService.IntegrityDebugNotificationBurst, messages.Count);

            // 6th alert for the same device without a lock transition is suppressed.
            await Molly.SubmitAlertAsync(token1, IntegrityPayload(token1, "usb", requestServerLock: false), default);
            await Molly.WaitForPendingAlertsAsync();

            Assert.Equal(MollyService.IntegrityDebugNotificationBurst, messages.Count);

            // A server lock transition bypasses the per-device rate limit.
            await Molly.SubmitAlertAsync(token1, IntegrityPayload(token1, "adb", requestServerLock: true), default);
            await Molly.WaitForPendingAlertsAsync();

            Assert.Equal(MollyService.IntegrityDebugNotificationBurst + 1, messages.Count);
            Assert.Contains("locked", messages[^1], StringComparison.OrdinalIgnoreCase);
            Assert.True((await _fixture.GetEntryAsync(id1)).LockRequested);

            // A subsequent lock-requesting alert when already locked is not a transition and stays rate-limited.
            await Molly.SubmitAlertAsync(token1, IntegrityPayload(token1, "adb", requestServerLock: true), default);
            await Molly.WaitForPendingAlertsAsync();

            Assert.Equal(MollyService.IntegrityDebugNotificationBurst + 1, messages.Count);

            // A different device has its own independent allowance.
            await Molly.SubmitAlertAsync(token2, IntegrityPayload(token2, "usb", requestServerLock: false), default);
            await Molly.WaitForPendingAlertsAsync();

            Assert.Equal(MollyService.IntegrityDebugNotificationBurst + 2, messages.Count);
        }
        finally
        {
            Molly.DebugNotificationSink = previousSink;
        }
    }
}
