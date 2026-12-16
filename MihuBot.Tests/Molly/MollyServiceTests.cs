using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using MihuBot.Configuration;
using MihuBot.Helpers.Crypto;
using MihuBot.Molly;
using MihuBot.Molly.Alerts;
using MihuBot.Molly.Attestation;
using MihuBot.Molly.Provisioning;
using MihuBot.Tests.Configuration;

namespace MihuBot.Tests.Molly;

public sealed class MollyServiceTests : IClassFixture<MollyServiceFixture>
{
    private readonly MollyServiceFixture _fixture;
    private MollyService Molly => _fixture.Service;

    public MollyServiceTests(MollyServiceFixture fixture) => _fixture = fixture;

    private async Task<MollyLoginResult> RegisterAsync(string? keyHash = null) =>
        await _fixture.LoginAsync(keyHash ?? MollyTestKeys.NewKeyHash());

    /// <summary>The real entry id behind the opaque token a login hands out.</summary>
    private Guid IdOf(MollyLoginResult result) => _fixture.Unprotect(result.ProtectedId);

    /// <summary>A check-in is recorded as the time it happened.</summary>
    private static void AssertSeenJustNow(DateTime lastSeen) =>
        Assert.InRange(lastSeen, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);

    [Fact]
    public async Task Login_UnknownKeyHash_RegistersNewEntry()
    {
        MollyLoginResult result = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, result.Status);
        Assert.NotEqual(Guid.Empty, IdOf(result));
        Assert.Equal(64, result.ServerHmac!.Length);
        Assert.Equal(MollyCommand.None, result.Command);
    }

    [Fact]
    public async Task Login_NewEntry_IsNeitherLockedNorWiped()
    {
        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(await RegisterAsync()));

        Assert.False(entry.LockRequested);
        Assert.False(entry.WipeRequested);
    }

    [Fact]
    public async Task Login_NeverExposesTheRealId()
    {
        MollyLoginResult result = await RegisterAsync();

        Assert.NotNull(result.ProtectedId);
        Assert.DoesNotContain(IdOf(result).ToString(), result.ProtectedId);
    }

    [Fact]
    public async Task Login_IssuesADifferentTokenEachTime()
    {
        string keyHash = MollyTestKeys.NewKeyHash();

        MollyLoginResult first = await RegisterAsync(keyHash);
        MollyLoginResult second = await RegisterAsync(keyHash);

        // Same entry, but the tokens must not be reusable as a stable identifier.
        Assert.NotEqual(first.ProtectedId, second.ProtectedId);
        Assert.Equal(IdOf(first), IdOf(second));
    }

    [Fact]
    public async Task Login_SameKeyHash_ReturnsSameIdAndServerHmac()
    {
        string keyHash = MollyTestKeys.NewKeyHash();

        MollyLoginResult first = await RegisterAsync(keyHash);
        MollyLoginResult second = await RegisterAsync(keyHash);

        Assert.Equal(IdOf(first), IdOf(second));
        Assert.Equal(first.ServerHmac, second.ServerHmac);
    }

    [Fact]
    public async Task Login_DifferentKeyHashes_ProduceDifferentEntries()
    {
        MollyLoginResult first = await RegisterAsync();
        MollyLoginResult second = await RegisterAsync();

        Assert.NotEqual(IdOf(first), IdOf(second));
        Assert.NotEqual(first.ServerHmac, second.ServerHmac);
    }

    [Fact]
    public async Task Login_StoresNothingInPlaintext()
    {
        MollyLoginResult result = await RegisterAsync();
        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(result));

        Assert.NotNull(entry.EncryptedServerHmac);
        Assert.False(entry.EncryptedServerHmac.AsSpan().IndexOf(result.ServerHmac!) >= 0, "The server HMAC must not be stored unencrypted.");

        // The salt is stored inline, ahead of the ciphertext, and the layer tags add to its length.
        Assert.Equal(CascadeAead.OverheadInBytes + 64, entry.EncryptedServerHmac.Length);
    }

    [Fact]
    public void LegacyXAesGcmFields_AreStillDecrypted()
    {
        var entry = new MollyDbEntry { Id = Guid.NewGuid() };
        byte[] associatedData = [.. entry.Id.ToByteArray(), 3]; // EncryptedField.DeviceStatus
        byte[] key = HMACSHA512.HashData(MollyTestKeys.DatabaseKeyBytes, entry.Id.ToByteArray())[..32];

        using (var legacyAead = new XAesGcm(key))
        {
            entry.EncryptedDeviceStatus = legacyAead.Encrypt("""{"BatteryLevel":42,"AppVersion":"1.0"}"""u8, associatedData);
        }

        Assert.Equal(new MollyDeviceStatus(BatteryLevel: 42, AppVersion: "1.0"), Molly.TryDecryptDeviceStatus(entry));

        entry.EncryptedDeviceStatus[^1] ^= 0x01;
        Assert.Equal(new MollyDeviceStatus(), Molly.TryDecryptDeviceStatus(entry));
    }

    [Fact]
    public async Task EncryptedValues_UseAFreshSaltEachTime()
    {
        MollyLoginResult first = await RegisterAsync();
        MollyLoginResult second = await RegisterAsync();

        byte[] firstNonce = (await _fixture.GetEntryAsync(IdOf(first))).EncryptedServerHmac![..32];
        byte[] secondNonce = (await _fixture.GetEntryAsync(IdOf(second))).EncryptedServerHmac![..32];

        Assert.NotEqual(firstNonce, secondNonce);

        // Re-associating the same entry has to produce a different salt too.
        await Molly.AssociateAsync(first.ProtectedId, "same-name", default);
        byte[] nicknameNonce = (await _fixture.GetEntryAsync(IdOf(first))).EncryptedNickname![..32];

        await Molly.AssociateAsync(first.ProtectedId, "same-name", default);
        byte[] reassociatedNonce = (await _fixture.GetEntryAsync(IdOf(first))).EncryptedNickname![..32];

        Assert.NotEqual(nicknameNonce, reassociatedNonce);
    }

    [Fact]
    public void Configuration_RejectsAServerKeyThatIsTooShort()
    {
        string tooShort = Convert.ToBase64String(new byte[16]);

        Assert.Throws<ArgumentOutOfRangeException>(() => _fixture.CreateService(tooShort));
    }

    [Fact]
    public void Configuration_RejectsSecretsThatArentBase64()
    {
        Assert.Throws<FormatException>(() => _fixture.CreateService("not base64!"));
    }

    [Fact]
    public async Task Login_DifferentServerKey_DoesNotMatchExistingEntry()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult original = await RegisterAsync(keyHash);

        MollyService otherServer = _fixture.CreateService(MollyTestKeys.OtherDatabaseKey);
        MollyLoginResult result = await _fixture.LoginAsync(keyHash, otherServer);

        MollySealedIdTokens otherTokens = MollyTestKeys.CreateIdTokens(MollyTestKeys.OtherDatabaseKeyBytes);
        Assert.True(otherTokens.TryUnprotect(result.ProtectedId, out Guid otherId, out _));
        Assert.NotEqual(IdOf(original), otherId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not base64!")]
    [InlineData("AAAA")]                    // Decodes to 3 bytes, below the minimum.
    [InlineData("AAAAA")]                   // Length isn't a multiple of 4.
    public async Task Login_InvalidKeyHash_IsRejected(string? keyHash)
    {
        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(keyHash)).Status);
    }

    [Theory]
    [InlineData(16)]    // Below the 32 byte minimum.
    [InlineData(31)]
    [InlineData(257)]   // Above the 256 byte maximum.
    public async Task Login_KeyHashOutsideLengthBounds_IsRejected(int length)
    {
        string keyHash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(length));

        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(keyHash)).Status);
    }

    [Theory]
    [InlineData(32)]    // Exercises single-character base64 padding.
    [InlineData(33)]    // Exercises unpadded base64.
    [InlineData(34)]    // Exercises double-character base64 padding.
    [InlineData(256)]
    public async Task Login_KeyHashWithinLengthBounds_IsAccepted(int length)
    {
        string keyHash = Convert.ToBase64String(RandomNumberGenerator.GetBytes(length));

        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(keyHash)).Status);
    }

    [Fact]
    public async Task Login_KeyHashWithWhitespace_IsRejected()
    {
        string keyHash = MollyTestKeys.NewKeyHash();

        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(" " + keyHash)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(keyHash + "\n")).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(keyHash.Insert(4, " "))).Status);

        // Trailing whitespace that keeps the length a multiple of 4 must not sneak through.
        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(keyHash + "\n\n\n\n")).Status);
    }

    [Fact]
    public async Task Associate_StoresEncryptedNickname()
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.AssociateAsync(login.ProtectedId, "mihu", default)).Status);

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));
        Assert.NotNull(entry.EncryptedNickname);
        Assert.False(entry.EncryptedNickname.AsSpan().IndexOf("mihu"u8) >= 0, "The nickname must not be stored unencrypted.");

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));
        Assert.Equal("mihu", user.Nickname);
    }

    [Theory]
    [InlineData("a")]
    [InlineData("mihu")]
    [InlineData("a-considerably-longer-nickname")]
    [InlineData("ünïcödé-námé")]
    [InlineData("😀😀😀")]
    public async Task Associate_NicknamesRoundTrip(string nickname)
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.AssociateAsync(login.ProtectedId, nickname, default)).Status);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));
        Assert.Equal(nickname, user.Nickname);
    }

    [Theory]
    [InlineData('a', 1)]        // 1 byte per char.
    [InlineData('é', 2)]        // 2 bytes per char.
    [InlineData('한', 3)]       // 3 bytes per char.
    public async Task Associate_LimitIsMeasuredInUtf8Bytes(char character, int bytesPerChar)
    {
        int maxCharacters = MollyService.MaxNicknameLengthInBytes / bytesPerChar;

        // As many characters as fit within the byte limit.
        string nickname = new(character, maxCharacters);
        Assert.InRange(
            Encoding.UTF8.GetByteCount(nickname),
            MollyService.MaxNicknameLengthInBytes - bytesPerChar + 1,
            MollyService.MaxNicknameLengthInBytes);

        MollyLoginResult login = await RegisterAsync();
        Assert.Equal(MollyResultStatus.Ok, (await Molly.AssociateAsync(login.ProtectedId, nickname, default)).Status);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));
        Assert.Equal(nickname, user.Nickname);

        // One character more is over the byte limit, even though the character count is well under it.
        Assert.Equal(
            MollyResultStatus.InvalidRequest,
            (await Molly.AssociateAsync(login.ProtectedId, nickname + character, default)).Status);
    }

    [Fact]
    public async Task Associate_ManyCharactersOfFewBytes_IsAccepted()
    {
        // 64 ASCII characters is the limit, so a shorter multi-byte name is fine ...
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.AssociateAsync(login.ProtectedId, "😀😀😀", default)).Status);
    }

    [Fact]
    public async Task Associate_StoredNicknameLength_DoesNotDependOnTheNickname()
    {
        string[] nicknames =
        [
            "a",
            "mihu",
            "a-considerably-longer-nickname",
            "ünïcödé-námé",
            "😀😀😀",
            new('a', MollyService.MaxNicknameLengthInBytes),
        ];

        var lengths = new HashSet<int>();

        foreach (string nickname in nicknames)
        {
            MollyLoginResult login = await RegisterAsync();
            await Molly.AssociateAsync(login.ProtectedId, nickname, default);

            lengths.Add((await _fixture.GetEntryAsync(IdOf(login))).EncryptedNickname!.Length);
        }

        // A single distinct length means the ciphertext gives nothing away about the name.
        Assert.Single(lengths);
    }

    [Fact]
    public async Task Associate_ReplacingANickname_KeepsTheStoredLengthConstant()
    {
        MollyLoginResult login = await RegisterAsync();

        await Molly.AssociateAsync(login.ProtectedId, "a", default);
        int shortLength = (await _fixture.GetEntryAsync(IdOf(login))).EncryptedNickname!.Length;

        await Molly.AssociateAsync(login.ProtectedId, new string('a', MollyService.MaxNicknameLengthInBytes), default);
        int longLength = (await _fixture.GetEntryAsync(IdOf(login))).EncryptedNickname!.Length;

        Assert.Equal(shortLength, longLength);
    }

    [Fact]
    public async Task Associate_TooLongNickname_IsRejected()
    {
        MollyLoginResult login = await RegisterAsync();
        string nickname = new('a', MollyService.MaxNicknameLengthInBytes + 1);

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.AssociateAsync(login.ProtectedId, nickname, default)).Status);
    }

    [Fact]
    public async Task Associate_MaxLengthNickname_IsAccepted()
    {
        MollyLoginResult login = await RegisterAsync();
        string nickname = new('a', MollyService.MaxNicknameLengthInBytes);

        Assert.Equal(MollyResultStatus.Ok, (await Molly.AssociateAsync(login.ProtectedId, nickname, default)).Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Associate_MissingNickname_IsRejected(string? nickname)
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.AssociateAsync(login.ProtectedId, nickname, default)).Status);
    }

    [Fact]
    public async Task Associate_MalformedToken_IsRejected()
    {
        // A raw guid is no longer a usable identifier - only a token issued by this process is.
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.AssociateAsync(Guid.NewGuid().ToString(), "mihu", default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.AssociateAsync("not-a-token", "mihu", default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.AssociateAsync(null, "mihu", default)).Status);
    }

    [Fact]
    public async Task Associate_TokenForADeletedEntry_ReturnsWipe()
    {
        MollyLoginResult login = await RegisterAsync();

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-90));
        await Molly.DeleteUnassociatedEntriesAsync();

        // The token still decrypts, but its entry - and the key material needed to recover the
        // device's data - is gone, so the device is told to wipe rather than left on a dead token.
        MollyCommandResult result = await Molly.AssociateAsync(login.ProtectedId, "mihu", default);
        Assert.Equal(MollyResultStatus.Command, result.Status);
        Assert.Equal(MollyCommand.Wipe, result.Command);
    }

    [Fact]
    public async Task Ping_TokenForADeletedEntry_ReturnsWipe()
    {
        MollyLoginResult login = await RegisterAsync();

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-90));
        await Molly.DeleteUnassociatedEntriesAsync();

        MollyCommandResult result = await Molly.PingAsync(login.ProtectedId, null, null, null, default);
        Assert.Equal(MollyResultStatus.Command, result.Status);
        Assert.Equal(MollyCommand.Wipe, result.Command);
    }

    [Fact]
    public async Task Alert_TokenForADeletedEntry_ReturnsWipe()
    {
        MollyLoginResult login = await RegisterAsync();

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-90));
        await Molly.DeleteUnassociatedEntriesAsync();

        MollyCommandResult result = await Molly.SubmitAlertAsync(login.ProtectedId, Encoding.UTF8.GetBytes("""{"type":"test"}"""), default);
        Assert.Equal(MollyResultStatus.Command, result.Status);
        Assert.Equal(MollyCommand.Wipe, result.Command);
    }

    [Fact]
    public async Task Ping_KnownId_ReturnsOk()
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Status);
    }

    [Fact]
    public async Task Ping_WithoutId_IsStillALivenessCheck()
    {
        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(null, null, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync("", null, null, null, default)).Status);
    }

    [Fact]
    public async Task ReportPasswordDashboardAction_WithoutDiscord_DoesNothing()
    {
        // The fixture has no Discord connection, and a dashboard action must not fail because of it.
        await Molly.ReportPasswordDashboardActionAsync("wipe");
    }

    [Fact]
    public async Task Ping_ReportsDeviceStatus()
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, 42, false, "1.2.3", default)).Status);

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));

        Assert.NotNull(entry.EncryptedDeviceStatus);
        Assert.DoesNotContain("1.2.3", Encoding.UTF8.GetString(entry.EncryptedDeviceStatus));
        Assert.Equal(new MollyDeviceStatus(42, false, "1.2.3"), Molly.TryDecryptDeviceStatus(entry));
    }

    [Fact]
    public async Task Ping_WithoutDeviceStatus_KeepsWhatWasLastReported()
    {
        MollyLoginResult login = await RegisterAsync();

        await Molly.PingAsync(login.ProtectedId, 42, true, "1.2.3", default);
        await Molly.PingAsync(login.ProtectedId, null, null, null, default);

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));

        Assert.Equal(new MollyDeviceStatus(42, true, "1.2.3"), Molly.TryDecryptDeviceStatus(entry));
    }

    [Fact]
    public async Task Ping_UpdatesAppVersionIndependentlyOfOtherStatus()
    {
        MollyLoginResult login = await RegisterAsync();

        await Molly.PingAsync(login.ProtectedId, 42, true, "1.2.3", default);
        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, null, null, "2.0.0-beta.1", default)).Status);

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));

        Assert.Equal(new MollyDeviceStatus(42, true, "2.0.0-beta.1"), Molly.TryDecryptDeviceStatus(entry));
    }

    [Fact]
    public async Task Ping_NewEntry_HasNoDeviceStatusYet()
    {
        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(await RegisterAsync()));

        Assert.Null(entry.EncryptedDeviceStatus);
        Assert.Equal(new MollyDeviceStatus(), Molly.TryDecryptDeviceStatus(entry));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(101)]
    public async Task Ping_BatteryLevelOutsideOfRange_IsRejected(int batteryLevel)
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(login.ProtectedId, batteryLevel, null, null, default)).Status);
        Assert.Null((await _fixture.GetEntryAsync(IdOf(login))).EncryptedDeviceStatus);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    public async Task Ping_BatteryLevelAtTheEdgeOfTheRange_IsAccepted(int batteryLevel)
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, batteryLevel, null, null, default)).Status);
        Assert.Equal(batteryLevel, Molly.TryDecryptDeviceStatus(await _fixture.GetEntryAsync(IdOf(login))).BatteryLevel);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abcdefghijklmnopqrstuvwxyzABCDEF")]
    [InlineData("GHIJKLMNOPQRSTUVWXYZ0123456789._")]
    [InlineData("1.0-beta_9")]
    public async Task Ping_ValidAppVersion_IsAccepted(string version)
    {
        MollyLoginResult login = await RegisterAsync();

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, null, null, version, default)).Status);
        Assert.Equal(version, Molly.TryDecryptDeviceStatus(await _fixture.GetEntryAsync(IdOf(login))).AppVersion);
    }

    [Theory]
    [InlineData("12345678901234567890123456789012345")]
    [InlineData("1.0 beta")]
    [InlineData("1.0+build")]
    [InlineData("1.0\n")]
    [InlineData("1.0\u0000")]
    [InlineData("1.0\u00e9")]
    [InlineData("1.0\u0661")]
    [InlineData("1.0/")]
    public async Task Ping_InvalidAppVersion_RejectsEntireUpdate(string version)
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);
        MollyDbEntry before = await _fixture.GetEntryAsync(IdOf(login));

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(login.ProtectedId, 99, false, version, default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(null, null, null, version, default)).Status);

        MollyDbEntry after = await _fixture.GetEntryAsync(IdOf(login));
        Assert.Equal(before.EncryptedDeviceStatus, after.EncryptedDeviceStatus);
        Assert.Equal(before.LastSeenAt, after.LastSeenAt);
    }

    [Fact]
    public async Task Ping_AppVersionPadding_HidesVersionLengthAndRoundTrips()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, new string('a', MollyService.MaxAppVersionLength), default);
        int encryptedLength = (await _fixture.GetEntryAsync(IdOf(login))).EncryptedDeviceStatus!.Length;

        for (int length = 0; length <= MollyService.MaxAppVersionLength; length++)
        {
            string version = new('a', length);
            await Molly.PingAsync(login.ProtectedId, null, null, version, default);

            MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));
            Assert.Equal(encryptedLength, entry.EncryptedDeviceStatus!.Length);
            Assert.Equal(new MollyDeviceStatus(42, true, version), Molly.TryDecryptDeviceStatus(entry));
        }
    }

    [Fact]
    public async Task Ping_IdenticalDeviceStatus_UsesFreshEncryption()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);
        MollyDbEntry before = await _fixture.GetEntryAsync(IdOf(login));

        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);
        MollyDbEntry after = await _fixture.GetEntryAsync(IdOf(login));

        Assert.NotEqual(before.EncryptedDeviceStatus, after.EncryptedDeviceStatus);
        Assert.Equal(Molly.TryDecryptDeviceStatus(before), Molly.TryDecryptDeviceStatus(after));
    }

    [Fact]
    public async Task DeviceStatus_CannotBeTamperedWithOrMovedBetweenEntriesOrFields()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);
        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));
        byte[] encrypted = entry.EncryptedDeviceStatus!;

        entry.EncryptedDeviceStatus = [.. encrypted];
        entry.EncryptedDeviceStatus[^1] ^= 1;
        Assert.Equal(new MollyDeviceStatus(), Molly.TryDecryptDeviceStatus(entry));

        entry.EncryptedDeviceStatus = encrypted;
        entry.Id = Guid.NewGuid();
        Assert.Equal(new MollyDeviceStatus(), Molly.TryDecryptDeviceStatus(entry));

        entry.Id = IdOf(login);
        entry.EncryptedDeviceStatus = entry.EncryptedServerHmac;
        Assert.Equal(new MollyDeviceStatus(), Molly.TryDecryptDeviceStatus(entry));

        entry.EncryptedDeviceStatus = encrypted;
        MollyService otherServer = _fixture.CreateService(MollyTestKeys.OtherDatabaseKey);
        Assert.Equal(new MollyDeviceStatus(), otherServer.TryDecryptDeviceStatus(entry));
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(null, false)]
    public async Task Ping_PartialStatus_PreservesOtherEncryptedFields(int? battery, bool? location)
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);

        await Molly.PingAsync(login.ProtectedId, battery, location, null, default);

        MollyDeviceStatus status = Molly.TryDecryptDeviceStatus(await _fixture.GetEntryAsync(IdOf(login)));
        Assert.Equal(new MollyDeviceStatus(battery ?? 42, location ?? true, "1.0"), status);
    }

    [Fact]
    public async Task CorruptedDeviceStatus_DoesNotBreakTheDashboard()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "corrupted-status-user", default);
        await _fixture.SetEncryptedDeviceStatusAsync(IdOf(login), [1, 2, 3]);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));

        Assert.Equal("corrupted-status-user", user.Nickname);
        Assert.Null(user.BatteryLevel);
        Assert.Null(user.LocationEnabled);
        Assert.Null(user.AppVersion);
    }

    [Fact]
    public async Task Ping_CorruptedDeviceStatus_RecoversWithNewlyReportedFields()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.PingAsync(login.ProtectedId, 42, true, "1.0", default);
        await _fixture.SetEncryptedDeviceStatusAsync(IdOf(login), [1, 2, 3]);

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, null, null, "2.0", default)).Status);

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));
        Assert.Equal(new MollyDeviceStatus(AppVersion: "2.0"), Molly.TryDecryptDeviceStatus(entry));
    }

    [Fact]
    public async Task Ping_MalformedToken_IsRejected()
    {
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(Guid.NewGuid().ToString(), null, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync("not-a-token", null, null, null, default)).Status);
    }

    [Fact]
    public async Task Ping_TokenFromAnotherServerKey_IsRejected()
    {
        // Tokens are bound to the server key, so one issued under a different key can't be unprotected.
        string foreignToken = MollyTestKeys.CreateIdTokens(MollyTestKeys.OtherDatabaseKeyBytes).Protect(Guid.NewGuid(), DateTime.UtcNow);

        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(foreignToken, null, null, null, default)).Status);
    }

    [Theory]
    [InlineData("ping")]
    [InlineData("alert")]
    [InlineData("associate")]
    public async Task Tokens_FromBeforeTheLastLogin_AreRejectedOnceTheNewerTokenIsUsed(string action)
    {
        // A copied token stops working once the device uses the token of a newer login. Until then it
        // keeps working: the newer login's response may never have reached the device.
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult first = await _fixture.LoginAsync(keyHash);
        MollyLoginResult second = await _fixture.LoginAsync(keyHash);

        Assert.Equal(MollyResultStatus.Ok, await SendAsync(first.ProtectedId));
        Assert.Equal(MollyResultStatus.Ok, await SendAsync(second.ProtectedId));
        Assert.Equal(MollyResultStatus.InvalidRequest, await SendAsync(first.ProtectedId));
        Assert.Equal(MollyResultStatus.Ok, await SendAsync(second.ProtectedId));

        async Task<MollyResultStatus> SendAsync(string? token) => action switch
        {
            "ping" => (await Molly.PingAsync(token, 42, null, null, default)).Status,
            "alert" => (await Molly.SubmitAlertAsync(token, """{"type":"test"}"""u8.ToArray(), default)).Status,
            _ => (await Molly.AssociateAsync(token, "superseded", default)).Status,
        };
    }

    [Fact]
    public async Task UsingAnOlderToken_NeverRevivesItAfterANewerOneWasUsed()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult first = await _fixture.LoginAsync(keyHash);
        MollyLoginResult second = await _fixture.LoginAsync(keyHash);
        MollyLoginResult third = await _fixture.LoginAsync(keyHash);

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(third.ProtectedId, 42, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(second.ProtectedId, 42, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(first.ProtectedId, 42, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(third.ProtectedId, 42, null, null, default)).Status);
    }

    [Fact]
    public async Task Logins_SupersedeEarlierTokens_EvenIfTheClockSteppedBack()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        Guid id = IdOf(await _fixture.LoginAsync(keyHash));

        // As if the previous login happened before the server clock was stepped back.
        DateTime ahead = DateTime.UtcNow.AddMinutes(5);
        await _fixture.SetLastLoginAsync(id, ahead);
        string earlier = _fixture.IdTokens.Protect(id, ahead);

        MollyLoginResult login = await _fixture.LoginAsync(keyHash);

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(login.ProtectedId, 42, null, null, default)).Status);
        Assert.Equal(MollyResultStatus.InvalidRequest, (await Molly.PingAsync(earlier, 42, null, null, default)).Status);
    }

    [Fact]
    public async Task Lock_BlocksEveryEndpoint()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        await Molly.AssociateAsync(login.ProtectedId, "locked-user", default);

        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: true);

        MollyLoginResult locked = await _fixture.LoginAsync(keyHash);
        Assert.Equal(MollyLoginResult.Unregistered, locked);

        Assert.Equal(MollyCommand.Lock, (await Molly.AssociateAsync(login.ProtectedId, "new-name", default)).Command);
        Assert.Equal(MollyCommand.Lock, (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Command);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BlockedEndpoints_StillRecordThatTheDeviceCheckedIn(bool wipe)
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        Guid id = IdOf(login);

        await Molly.AssociateAsync(login.ProtectedId, "checked-in-user", default);

        if (wipe)
        {
            await Molly.RequestWipeAsync(id);
        }
        else
        {
            await Molly.SetLockRequestedAsync(id, lockRequested: true);
        }

        MollyCommand expected = wipe ? MollyCommand.Wipe : MollyCommand.Lock;

        // Each blocked endpoint has to refresh LastSeen even though it returns a command (or, for a locked login, unregistered).
        foreach (Func<Task<MollyCommand>> checkIn in (Func<Task<MollyCommand>>[])
        [
            async () => await _fixture.LoginAsync(keyHash) switch
            {
                { Status: MollyResultStatus.Unregistered } => MollyCommand.Lock,
                var result => result.Command,
            },
            async () => (await Molly.AssociateAsync(login.ProtectedId, "new-name", default)).Command,
            async () => (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Command,
        ])
        {
            await _fixture.SetLastSeenAsync(id, DateTime.UtcNow.AddDays(-10));

            Assert.Equal(expected, await checkIn());
            AssertSeenJustNow((await _fixture.GetEntryAsync(id)).LastSeenAt);
        }
    }

    [Fact]
    public async Task Unlock_RestoresAccess()    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);

        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: true);
        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: false);

        MollyLoginResult result = await _fixture.LoginAsync(keyHash);
        Assert.Equal(MollyResultStatus.Ok, result.Status);
        Assert.Equal(login.ServerHmac, result.ServerHmac);
    }

    [Fact]
    public async Task Wipe_DeletesSecretsButKeepsServingTheCommand()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        await Molly.AssociateAsync(login.ProtectedId, "wiped-user", default);

        Assert.NotNull((await _fixture.GetEntryAsync(IdOf(login))).EncryptedAttestationState);

        await Molly.RequestWipeAsync(IdOf(login));

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));
        Assert.Null(entry.EncryptedServerHmac);
        Assert.Null(entry.EncryptedAttestationState);
        Assert.True(entry.WipeRequested);
        Assert.True(entry.LockRequested);

        // The nickname is kept so the entry still shows up on the dashboard.
        Assert.NotNull(entry.EncryptedNickname);

        Assert.Equal(MollyCommand.Wipe, (await _fixture.LoginAsync(keyHash)).Command);
        Assert.Equal(MollyCommand.Wipe, (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Command);
    }

    [Fact]
    public async Task Wipe_CannotBeUndoneByUnlocking()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);

        await Molly.RequestWipeAsync(IdOf(login));
        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: false);

        Assert.Equal(MollyCommand.Wipe, (await _fixture.LoginAsync(keyHash)).Command);
    }

    [Fact]
    public async Task Delete_RemovesTheEntryAndItsAlerts()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        await Molly.AssociateAsync(login.ProtectedId, "deleted-user", default);
        await Molly.SubmitAlertAsync(login.ProtectedId, Encoding.UTF8.GetBytes("""{"type":"test"}"""), default);

        Assert.Equal(1, await _fixture.CountAlertsAsync(IdOf(login)));

        await Molly.DeleteEntryAsync(IdOf(login));

        Assert.False(await _fixture.EntryExistsAsync(IdOf(login)));
        Assert.Equal(0, await _fixture.CountAlertsAsync(IdOf(login)));

        // Nothing is left to serve a command from, so the device just registers again.
        Assert.Equal(MollyCommand.None, (await _fixture.LoginAsync(keyHash)).Command);
    }

    [Fact]
    public async Task TamperedNickname_IsRejectedRatherThanDecryptedToGarbage()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "tampered-user", default);

        byte[] encrypted = (await _fixture.GetEntryAsync(IdOf(login))).EncryptedNickname!;

        // Under CBC an attacker with database write access could flip bits straight through into the
        // plaintext. Every byte now has to be covered by the tag.
        for (int i = 0; i < encrypted.Length; i++)
        {
            byte[] tampered = (byte[])encrypted.Clone();
            tampered[i] ^= 0x01;

            await _fixture.SetEncryptedNicknameAsync(IdOf(login), tampered);

            MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));
            Assert.Equal("<unknown>", user.Nickname);
        }
    }

    [Fact]
    public async Task CiphertextsFromAnotherEntry_AreRejected()
    {
        MollyLoginResult first = await RegisterAsync();
        MollyLoginResult second = await RegisterAsync();

        await Molly.AssociateAsync(first.ProtectedId, "first-user", default);
        await Molly.AssociateAsync(second.ProtectedId, "second-user", default);

        byte[] stolen = (await _fixture.GetEntryAsync(IdOf(second))).EncryptedNickname!;

        // The entry id is the associated data, so a ciphertext is bound to the row it was written for.
        await _fixture.SetEncryptedNicknameAsync(IdOf(first), stolen);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(first));
        Assert.Equal("<unknown>", user.Nickname);
    }

    [Fact]
    public async Task CorruptedServerHmac_IsReportedAsInvalidRatherThanThrowing()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);

        // Too short to even contain a nonce and tag.
        await _fixture.SetEncryptedServerHmacAsync(IdOf(login), [1, 2, 3]);

        await Assert.ThrowsAsync<CryptographicException>(() => _fixture.LoginAsync(keyHash));
    }

    [Fact]
    public async Task CorruptedNickname_DoesNotBreakTheDashboard()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "corrupted-user", default);

        await _fixture.SetEncryptedNicknameAsync(IdOf(login), [1, 2, 3]);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Id == IdOf(login));
        Assert.Equal("<unknown>", user.Nickname);
    }

    [Fact]
    public async Task CreateFakeEntry_ShowsUpOnTheDashboard()
    {
        string nickname = $"dummy-{Guid.NewGuid():N}";

        await Molly.CreateFakeEntryAsync(nickname);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Nickname == nickname);

        // It has to be a normal, fully usable entry rather than a special case.
        Assert.False(user.LockRequested);
        Assert.False(user.WipeRequested);
        Assert.InRange(user.CreatedAt, DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow);
    }

    [Fact]
    public async Task CreateFakeEntry_StartsMuted()
    {
        string nickname = $"dummy-{Guid.NewGuid():N}"[..24];

        await Molly.CreateFakeEntryAsync(nickname);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Nickname == nickname);

        Assert.True(user.AlertsMuted);
    }

    [Fact]
    public async Task CreateFakeEntry_AlsoReportsDeviceStatus()
    {
        string nickname = $"dummy-{Guid.NewGuid():N}"[..24];

        await Molly.CreateFakeEntryAsync(nickname);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Nickname == nickname);

        Assert.NotNull(user.LocationEnabled);
        Assert.InRange(user.BatteryLevel!.Value, 0, 100);

        // Seeded with a plausible attested state, so the dashboard's details have something to show.
        Assert.Equal(new MollyKnownDevice("Google Pixel 8 Pro", "GrapheneOS"), MollyKnownDevice.TryIdentify(user.Attestation!.VerifiedBootKey));
        Assert.Equal("1.0.0", user.AppVersion);
        Assert.Equal(100, user.Attestation.AppVersion);
    }

    [Fact]
    public async Task CreateFakeEntry_AlsoSeedsALocationAlert()
    {
        string nickname = $"dummy-{Guid.NewGuid():N}"[..24];

        await Molly.CreateFakeEntryAsync(nickname);

        MollyUserInfo user = Assert.Single(await Molly.GetRegisteredUsersAsync(), u => u.Nickname == nickname);
        MollyAlertInfo alert = Assert.Single(await Molly.GetRecentAlertsAsync(), a => a.EntryId == user.Id);

        Assert.Equal(MollyAlertType.Location, alert.Type);
        Assert.NotNull(alert.Summary);
    }

    [Fact]
    public async Task CreateFakeEntry_IsIndependentOfOtherEntries()
    {
        await Molly.CreateFakeEntryAsync("dummy-one");
        await Molly.CreateFakeEntryAsync("dummy-two");

        MollyUserInfo[] users = await Molly.GetRegisteredUsersAsync();

        Assert.NotEqual(
            Assert.Single(users, u => u.Nickname == "dummy-one").Id,
            Assert.Single(users, u => u.Nickname == "dummy-two").Id);
    }

    [Fact]
    public async Task GetRegisteredUsers_OnlyReturnsAssociatedEntries()
    {
        MollyLoginResult associated = await RegisterAsync();
        MollyLoginResult unassociated = await RegisterAsync();

        await Molly.AssociateAsync(associated.ProtectedId, "listed-user", default);

        MollyUserInfo[] users = await Molly.GetRegisteredUsersAsync();

        Assert.Contains(users, u => u.Id == IdOf(associated));
        Assert.DoesNotContain(users, u => u.Id == IdOf(unassociated));
    }

    [Fact]
    public async Task DeleteUnassociatedEntries_OnlyRemovesStaleUnassociatedEntries()
    {
        DateTime now = DateTime.UtcNow;

        MollyLoginResult stale = await RegisterAsync();
        MollyLoginResult seenToday = await RegisterAsync();
        MollyLoginResult onTheThreshold = await RegisterAsync();
        MollyLoginResult oldButAssociated = await RegisterAsync();

        await Molly.AssociateAsync(oldButAssociated.ProtectedId, "kept-user", default);

        // Entries are dropped once they haven't been seen for MollyService.UnassociatedEntryRetention (2 days).
        await _fixture.SetLastSeenAsync(IdOf(stale), now.AddDays(-3));
        await _fixture.SetLastSeenAsync(IdOf(seenToday), now);
        await _fixture.SetLastSeenAsync(IdOf(onTheThreshold), now.AddDays(-2).AddMinutes(1));
        await _fixture.SetLastSeenAsync(IdOf(oldButAssociated), now.AddDays(-400));

        await Molly.DeleteUnassociatedEntriesAsync();

        Assert.False(await _fixture.EntryExistsAsync(IdOf(stale)));
        Assert.True(await _fixture.EntryExistsAsync(IdOf(seenToday)));
        Assert.True(await _fixture.EntryExistsAsync(IdOf(onTheThreshold)));
        Assert.True(await _fixture.EntryExistsAsync(IdOf(oldButAssociated)));
    }

    [Fact]
    public async Task LockInactiveEntries_LocksEntriesPastTheThreshold()
    {
        DateTime now = DateTime.UtcNow;

        MollyLoginResult inactive = await RegisterAsync();
        MollyLoginResult onTheThreshold = await RegisterAsync();
        MollyLoginResult recent = await RegisterAsync();

        await Molly.AssociateAsync(inactive.ProtectedId, "inactive-user", default);
        await Molly.AssociateAsync(onTheThreshold.ProtectedId, "threshold-user", default);
        await Molly.AssociateAsync(recent.ProtectedId, "recent-user", default);

        // Entries are locked once they haven't been seen for MollyService.InactivityLockThreshold (7 days).
        await _fixture.SetLastSeenAsync(IdOf(inactive), now.AddDays(-8));
        await _fixture.SetLastSeenAsync(IdOf(onTheThreshold), now.AddDays(-7).AddMinutes(1));
        await _fixture.SetLastSeenAsync(IdOf(recent), now.AddDays(-6));

        await Molly.LockInactiveEntriesAsync();

        Assert.True((await _fixture.GetEntryAsync(IdOf(inactive))).LockRequested);
        Assert.False((await _fixture.GetEntryAsync(IdOf(onTheThreshold))).LockRequested);
        Assert.False((await _fixture.GetEntryAsync(IdOf(recent))).LockRequested);
    }

    [Fact]
    public async Task LockInactiveEntries_LocksTheEntry()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        await Molly.AssociateAsync(login.ProtectedId, "gone-quiet", default);

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-30));
        await Molly.LockInactiveEntriesAsync();

        Assert.Equal(MollyLoginResult.Unregistered, await _fixture.LoginAsync(keyHash));
        Assert.Equal(MollyCommand.Lock, (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Command);
    }

    [Fact]
    public async Task LockInactiveEntries_LeavesWipedEntriesAlone()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "wiped-and-inactive", default);
        await Molly.RequestWipeAsync(IdOf(login));

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-30));
        await Molly.LockInactiveEntriesAsync();

        MollyDbEntry entry = await _fixture.GetEntryAsync(IdOf(login));

        // A wipe outranks a lock, and must not be downgraded by the maintenance pass.
        Assert.True(entry.WipeRequested);
        Assert.True(entry.LockRequested);
        Assert.Equal(MollyCommand.Wipe, (await Molly.PingAsync(login.ProtectedId, null, null, null, default)).Command);
    }

    [Fact]
    public async Task LockInactiveEntries_DoesNotUnlockAnythingOrTouchActiveEntries()
    {
        MollyLoginResult active = await RegisterAsync();
        MollyLoginResult manuallyLocked = await RegisterAsync();

        await Molly.AssociateAsync(active.ProtectedId, "still-here", default);
        await Molly.AssociateAsync(manuallyLocked.ProtectedId, "locked-by-admin", default);

        await Molly.SetLockRequestedAsync(IdOf(manuallyLocked), lockRequested: true);

        await Molly.LockInactiveEntriesAsync();

        Assert.False((await _fixture.GetEntryAsync(IdOf(active))).LockRequested);
        Assert.True((await _fixture.GetEntryAsync(IdOf(manuallyLocked))).LockRequested);
    }

    [Fact]
    public async Task LockInactiveEntries_CanBeUndoneByAnAdmin()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        await Molly.AssociateAsync(login.ProtectedId, "back-again", default);

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-30));
        await Molly.LockInactiveEntriesAsync();

        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: false);

        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(keyHash)).Status);
    }

    [Fact]
    public async Task Unlock_RefreshesLastSeen_SoTheSweepDoesNotImmediatelyRelock()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult login = await _fixture.LoginAsync(keyHash);
        Guid id = IdOf(login);

        await Molly.AssociateAsync(login.ProtectedId, "unlocked-user", default);

        await _fixture.SetLastSeenAsync(id, DateTime.UtcNow.AddDays(-30));
        await Molly.LockInactiveEntriesAsync();
        Assert.True((await _fixture.GetEntryAsync(id)).LockRequested);

        await Molly.SetLockRequestedAsync(id, lockRequested: false);

        AssertSeenJustNow((await _fixture.GetEntryAsync(id)).LastSeenAt);

        // The device now gets a full window to check in rather than being locked again straight away.
        await Molly.LockInactiveEntriesAsync();

        Assert.False((await _fixture.GetEntryAsync(id)).LockRequested);
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(keyHash)).Status);
    }

    [Fact]
    public async Task Lock_DoesNotChangeLastSeen()
    {
        DateTime lastSeen = DateTime.UtcNow.AddDays(-3);

        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "locked-user", default);
        await _fixture.SetLastSeenAsync(IdOf(login), lastSeen);

        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: true);

        // Locking is not a check-in, so the dashboard keeps showing when the device was last heard from.
        Assert.Equal(lastSeen, (await _fixture.GetEntryAsync(IdOf(login))).LastSeenAt);
    }

    [Fact]
    public async Task DeleteUnassociatedEntries_KeepsWipedEntries()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.AssociateAsync(login.ProtectedId, "wiped-but-kept", default);
        await Molly.RequestWipeAsync(IdOf(login));

        await _fixture.SetLastSeenAsync(IdOf(login), DateTime.UtcNow.AddDays(-365));

        await Molly.DeleteUnassociatedEntriesAsync();

        Assert.True(await _fixture.EntryExistsAsync(IdOf(login)));
    }

    [Fact]
    public async Task DeleteUnassociatedEntries_DeletedEntryIsReRegisteredOnNextLogin()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult original = await _fixture.LoginAsync(keyHash);

        await _fixture.SetLastSeenAsync(IdOf(original), DateTime.UtcNow.AddDays(-90));
        await Molly.DeleteUnassociatedEntriesAsync();

        MollyLoginResult reRegistered = await _fixture.LoginAsync(keyHash);

        Assert.Equal(MollyResultStatus.Ok, reRegistered.Status);
        Assert.NotEqual(IdOf(original), IdOf(reRegistered));
    }

    [Fact]
    public async Task Login_UnknownKeyHashWithoutAToken_IsUnregisteredAndRegistersNothing()
    {
        int entries = await _fixture.CountEntriesAsync();

        MollyLoginResult result = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash(), withRegistrationToken: false);

        Assert.Equal(MollyResultStatus.Unregistered, result.Status);
        Assert.Null(result.ServerHmac);
        Assert.Equal(entries, await _fixture.CountEntriesAsync());
    }

    [Fact]
    public async Task Login_RegistrationTokens_AreSingleUse()
    {
        string token = Molly.RegistrationTokens.IssueForDashboard().Token;

        Assert.Equal(MollyResultStatus.Ok, (await LoginWithTokenAsync(MollyTestKeys.NewKeyHash(), token)).Status);
        Assert.Equal(MollyResultStatus.Unregistered, (await LoginWithTokenAsync(MollyTestKeys.NewKeyHash(), token)).Status);
    }

    [Fact]
    public async Task Login_ATokenRedeemedForTheSameKeyHash_IsARetryRatherThanUnregistered()
    {
        string token = Molly.RegistrationTokens.IssueForDashboard().Token;
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult registered = await LoginWithTokenAsync(keyHash, token);

        // The entry isn't found (as while its registration is still being saved), but the token was redeemed for this key hash.
        await _fixture.SetLastSeenAsync(IdOf(registered), DateTime.UtcNow.AddDays(-90));
        await Molly.DeleteUnassociatedEntriesAsync();

        Assert.Equal(MollyResultStatus.InvalidRequest, (await LoginWithTokenAsync(keyHash, token)).Status);
    }

    [Fact]
    public async Task Login_ExpiredOrForeignRegistrationTokens_AreRejected()
    {
        string expired = Molly.RegistrationTokens.Protect(Guid.NewGuid(), DateTime.UtcNow - MollyRegistrationTokens.Lifetime - TimeSpan.FromSeconds(1));
        string foreign = new MollyRegistrationTokens(MollyTestKeys.OtherDatabaseKeyBytes, NullLogger.Instance, serviceConfiguration: null).Protect(Guid.NewGuid(), DateTime.UtcNow);
        string valid = Molly.RegistrationTokens.Protect(Guid.NewGuid(), DateTime.UtcNow - TimeSpan.FromHours(23));

        Assert.Equal(MollyResultStatus.Unregistered, (await LoginWithTokenAsync(MollyTestKeys.NewKeyHash(), expired)).Status);
        Assert.Equal(MollyResultStatus.Unregistered, (await LoginWithTokenAsync(MollyTestKeys.NewKeyHash(), foreign)).Status);
        Assert.Equal(MollyResultStatus.Ok, (await LoginWithTokenAsync(MollyTestKeys.NewKeyHash(), valid)).Status);
    }

    [Fact]
    public async Task Login_ARegistrationWhoseAttestationFails_DoesntSpendTheToken()
    {
        string token = Molly.RegistrationTokens.IssueForDashboard().Token;
        string keyHash = MollyTestKeys.NewKeyHash();

        MollyLoginResult rejected = await _fixture.LoginAsync(keyHash, options: new MollyTestProofOptions { IncludeEnrollmentEvidence = false }, withRegistrationToken: false, registrationToken: token);

        Assert.Equal(MollyResultStatus.InvalidRequest, rejected.Status);
        Assert.Equal(MollyResultStatus.Ok, (await LoginWithTokenAsync(keyHash, token)).Status);
    }

    [Fact]
    public async Task Login_WithASession_MovesTheEntryToTheNewKeyHashKeepingItsSecretAndPins()
    {
        string oldKeyHash = MollyTestKeys.NewKeyHash();
        string newKeyHash = MollyTestKeys.NewKeyHash();
        _fixture.ShareDevice(oldKeyHash, newKeyHash);

        MollyLoginResult original = await _fixture.LoginAsync(oldKeyHash);
        MollyDbEntry before = await _fixture.GetEntryAsync(IdOf(original));

        MollyLoginResult moved = await _fixture.LoginAsync(newKeyHash, sessionId: original.ProtectedId);

        Assert.Equal(MollyResultStatus.Ok, moved.Status);
        Assert.Equal(IdOf(original), IdOf(moved));
        Assert.Equal(original.ServerHmac, moved.ServerHmac);
        Assert.Equal(before.CreatedAt, (await _fixture.GetEntryAsync(IdOf(moved))).CreatedAt);

        // Until the device uses the new session, the old key hash still logs in, in case it never got the response.
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(oldKeyHash, withRegistrationToken: false)).Status);
        MollyLoginResult again = await _fixture.LoginAsync(newKeyHash, withRegistrationToken: false);
        Assert.Equal(MollyResultStatus.Ok, again.Status);

        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(again.ProtectedId, null, null, null, default)).Status);

        Assert.Null((await _fixture.GetEntryAsync(IdOf(moved))).PreviousDerivedHash);
        Assert.Equal(MollyResultStatus.Unregistered, (await _fixture.LoginAsync(oldKeyHash, withRegistrationToken: false)).Status);
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(newKeyHash, withRegistrationToken: false)).Status);
    }

    [Fact]
    public async Task Login_WithASession_ThenUsingTheOldKeyHash_DropsTheNewOne()
    {
        string oldKeyHash = MollyTestKeys.NewKeyHash();
        string newKeyHash = MollyTestKeys.NewKeyHash();
        _fixture.ShareDevice(oldKeyHash, newKeyHash);

        MollyLoginResult original = await _fixture.LoginAsync(oldKeyHash);
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(newKeyHash, sessionId: original.ProtectedId)).Status);

        // The passphrase change was abandoned: the device unlocks with the old passphrase and uses that session.
        MollyLoginResult unlocked = await _fixture.LoginAsync(oldKeyHash, withRegistrationToken: false);
        Assert.Equal(MollyResultStatus.Ok, (await Molly.PingAsync(unlocked.ProtectedId, null, null, null, default)).Status);

        Assert.Equal(MollyResultStatus.Unregistered, (await _fixture.LoginAsync(newKeyHash, withRegistrationToken: false)).Status);
        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(oldKeyHash, withRegistrationToken: false)).Status);
    }

    [Fact]
    public async Task Login_WithASession_FromAnotherDevice_IsRejectedWithoutLocking()
    {
        MollyLoginResult original = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash());

        MollyLoginResult result = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash(), device: new MollyTestDevice(), sessionId: original.ProtectedId);

        // A copied session id must not be enough to lock the entry.
        Assert.Equal(MollyResultStatus.InvalidRequest, result.Status);
        Assert.False((await _fixture.GetEntryAsync(IdOf(original))).LockRequested);
        Assert.Null((await _fixture.GetEntryAsync(IdOf(original))).PreviousDerivedHash);
    }

    [Fact]
    public async Task Login_WithASessionButWithoutItsProof_IsRejected()
    {
        string oldKeyHash = MollyTestKeys.NewKeyHash();
        string newKeyHash = MollyTestKeys.NewKeyHash();
        _fixture.ShareDevice(oldKeyHash, newKeyHash);

        MollyLoginResult original = await _fixture.LoginAsync(oldKeyHash);

        // The device's own attestation and a copied session id, but nothing only the unlocked app holds.
        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(newKeyHash, sessionId: original.ProtectedId, withSessionProof: false)).Status);
        Assert.Null((await _fixture.GetEntryAsync(IdOf(original))).PreviousDerivedHash);

        Assert.Equal(MollyResultStatus.Ok, (await _fixture.LoginAsync(newKeyHash, sessionId: original.ProtectedId)).Status);
    }

    [Fact]
    public async Task Login_WithASessionThatIsntFromTheLatestRecentLogin_IsInvalid()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyTestDevice device = _fixture.ShareDevice(keyHash, keyHash);

        // Not superseded (never used), but a later login happened: it doesn't prove the device knows the passphrase now.
        MollyLoginResult first = await _fixture.LoginAsync(keyHash);
        await _fixture.LoginAsync(keyHash);

        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(MollyTestKeys.NewKeyHash(), device: device, sessionId: first.ProtectedId)).Status);

        // The latest login's session, but too long ago.
        MollyLoginResult latest = await _fixture.LoginAsync(keyHash);
        DateTime stale = DateTime.UtcNow - MollyService.RekeyWindow - TimeSpan.FromMinutes(1);
        await _fixture.SetLastLoginAsync(IdOf(latest), stale);
        string staleSession = _fixture.IdTokens.Protect(IdOf(latest), stale);

        Assert.Equal(MollyResultStatus.InvalidRequest, (await _fixture.LoginAsync(MollyTestKeys.NewKeyHash(), device: device, sessionId: staleSession)).Status);
    }

    [Fact]
    public async Task Login_WithASupersededSession_IsInvalid()
    {
        string keyHash = MollyTestKeys.NewKeyHash();
        MollyLoginResult first = await _fixture.LoginAsync(keyHash);
        MollyLoginResult second = await _fixture.LoginAsync(keyHash);
        await Molly.PingAsync(second.ProtectedId, null, null, null, default);

        MollyLoginResult result = await _fixture.LoginAsync(MollyTestKeys.NewKeyHash(), device: _fixture.ShareDevice(keyHash, keyHash), sessionId: first.ProtectedId);

        Assert.Equal(MollyResultStatus.InvalidRequest, result.Status);
    }

    [Fact]
    public async Task IssueRegistrationToken_IsLimitedPerDevice()
    {
        MollyLoginResult login = await RegisterAsync();

        for (int i = 0; i < MollyRegistrationTokens.MaxPerDevicePerDay; i++)
        {
            MollyCommandResult issued = await Molly.IssueRegistrationTokenAsync(login.ProtectedId, default);

            Assert.Equal(MollyResultStatus.Ok, issued.Status);
            Assert.NotNull(issued.RegistrationToken);
        }

        MollyCommandResult limited = await Molly.IssueRegistrationTokenAsync(login.ProtectedId, default);

        Assert.Equal(MollyResultStatus.Ok, limited.Status);
        Assert.Null(limited.RegistrationToken);

        // Another device isn't affected.
        Assert.NotNull((await Molly.IssueRegistrationTokenAsync((await RegisterAsync()).ProtectedId, default)).RegistrationToken);
    }

    [Fact]
    public async Task IssueRegistrationToken_ForALockedEntry_ReturnsTheCommand()
    {
        MollyLoginResult login = await RegisterAsync();
        await Molly.SetLockRequestedAsync(IdOf(login), lockRequested: true);

        MollyCommandResult result = await Molly.IssueRegistrationTokenAsync(login.ProtectedId, default);

        Assert.Equal(MollyResultStatus.Command, result.Status);
        Assert.Null(result.RegistrationToken);
    }

    [Fact]
    public async Task IssueRegistrationToken_WhileDisabled_IsOmittedButTheDashboardCanStillIssue()
    {
        var services = new ServiceConfiguration(new TestConfigurationService());
        MollyService molly = _fixture.CreateService(MollyTestKeys.DatabaseKey, serviceConfiguration: services);
        MollyLoginResult login = await RegisterAsync();

        services.DisableMollyDeviceRegistrationTokens = true;

        MollyCommandResult disabled = await molly.IssueRegistrationTokenAsync(login.ProtectedId, default);

        Assert.Equal(MollyResultStatus.Ok, disabled.Status);
        Assert.Null(disabled.RegistrationToken);
        Assert.NotNull(molly.RegistrationTokens.IssueForDashboard().Token);

        services.DisableMollyDeviceRegistrationTokens = false;

        Assert.NotNull((await molly.IssueRegistrationTokenAsync(login.ProtectedId, default)).RegistrationToken);
    }

    private Task<MollyLoginResult> LoginWithTokenAsync(string keyHash, string token) =>
        _fixture.LoginAsync(keyHash, withRegistrationToken: false, registrationToken: token);

    [Fact]
    public void SetupCode_MatchesTheFormatTheClientParses()
    {
        // The same text as ControlServerSetupCodeTest in molly2.
        var code = new MollySetupCode("https://mihubot.xyz/api/molly", Base64Url.EncodeToString([.. Enumerable.Range(0, 64).Select(i => (byte)i)]), "abc_DEF-123");

        Assert.Equal("molly2://setup?url=https%3A%2F%2Fmihubot.xyz%2Fapi%2Fmolly&key=AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8gISIjJCUmJygpKissLS4vMDEyMzQ1Njc4OTo7PD0-Pw&token=abc_DEF-123", code.Text);
        Assert.StartsWith("data:image/png;base64,", code.ToQrCodeDataUri(), StringComparison.Ordinal);

        // The key pins the SHA-512 digest of the discovery bundle.
        MollySetupCode created = MollySetupCode.Create(code.ApiUrl, Convert.ToBase64String(MollyTestKeys.TransportPublicKeyBytes), code.Token);
        Assert.Equal(Base64Url.EncodeToString(SHA512.HashData(MollyTestKeys.TransportPublicKeyBytes)), created.Key);
    }
}
