using PCL.Core.App;
using PCL.Core.Utils.Secret;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace PCL.Core.Minecraft.CrossPlatform;

public enum McAccountType
{
    Offline,
    Microsoft
}

public sealed record McLauncherAccount(
    string Id,
    McAccountType Type,
    string PlayerName,
    string Uuid,
    string AccessToken = "0",
    string RefreshToken = "",
    DateTimeOffset? ExpiresAt = null,
    string? MicrosoftUserId = null);

public sealed class McAccountStore
{
    private sealed class PersistedAccountRecord
    {
        public string Id { get; set; } = string.Empty;
        public McAccountType Type { get; set; }
        public string PlayerName { get; set; } = string.Empty;
        public string Uuid { get; set; } = string.Empty;
        public string EncryptedAccessToken { get; set; } = string.Empty;
        public string EncryptedRefreshToken { get; set; } = string.Empty;
        public DateTimeOffset? ExpiresAt { get; set; }
        public string? MicrosoftUserId { get; set; }
    }

    private sealed class PersistedAccountDocument
    {
        public string? SelectedAccountId { get; set; }
        public List<PersistedAccountRecord> Accounts { get; set; } = [];
    }

    private static readonly JsonSerializerOptions _JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string _storeFilePath;
    private readonly List<McLauncherAccount> _accounts = [];
    private readonly object _syncLock = new();

    public McAccountStore(string? storeFilePath = null)
    {
        _storeFilePath = string.IsNullOrWhiteSpace(storeFilePath)
            ? Path.Combine(Paths.Data, "mac-accounts.json")
            : storeFilePath;
    }

    public string StoreFilePath => _storeFilePath;

    public IReadOnlyList<McLauncherAccount> Accounts
    {
        get { lock (_syncLock) return _accounts.ToArray(); }
    }

    public string? SelectedAccountId
    {
        get { lock (_syncLock) return field; }
        private set;
    }

    public McLauncherAccount? SelectedAccount
    {
        get
        {
            lock (_syncLock)
            {
                return _accounts.FirstOrDefault(a => string.Equals(a.Id, SelectedAccountId, StringComparison.Ordinal));
            }
        }
    }

    public void Load()
    {
        if (!File.Exists(_storeFilePath))
        {
            lock (_syncLock)
            {
                _accounts.Clear();
                SelectedAccountId = null;
            }
            return;
        }

        var json = File.ReadAllText(_storeFilePath);
        LoadFromJson(json);
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_storeFilePath))
        {
            lock (_syncLock)
            {
                _accounts.Clear();
                SelectedAccountId = null;
            }
            return;
        }

        var json = await File.ReadAllTextAsync(_storeFilePath, cancellationToken).ConfigureAwait(false);
        LoadFromJson(json);
    }

    public void Save()
    {
        var json = SerializeToJson();
        var dir = Path.GetDirectoryName(_storeFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(_storeFilePath, json);
    }

    public async Task SaveAsync(CancellationToken cancellationToken = default)
    {
        var json = SerializeToJson();
        var dir = Path.GetDirectoryName(_storeFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        await File.WriteAllTextAsync(_storeFilePath, json, cancellationToken).ConfigureAwait(false);
    }

    public McLauncherAccount AddOfflineAccount(string playerName, string? customUuid = null, bool select = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        var trimmed = playerName.Trim();
        var uuid = string.IsNullOrWhiteSpace(customUuid) ? ComputeOfflineUuid(trimmed) : NormalizeUuid(customUuid);

        lock (_syncLock)
        {
            var existing = _accounts.FirstOrDefault(a =>
                a.Type == McAccountType.Offline &&
                string.Equals(a.PlayerName, trimmed, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                if (select) SelectedAccountId = existing.Id;
                return existing;
            }

            var account = new McLauncherAccount(
                Id: $"offline:{Guid.NewGuid():N}",
                Type: McAccountType.Offline,
                PlayerName: trimmed,
                Uuid: uuid,
                AccessToken: "0",
                RefreshToken: string.Empty);

            _accounts.Add(account);
            if (select || SelectedAccountId is null)
                SelectedAccountId = account.Id;
            return account;
        }
    }

    public McLauncherAccount UpsertMicrosoftAccount(
        string playerName,
        string uuid,
        string accessToken,
        string refreshToken,
        DateTimeOffset? expiresAt = null,
        string? microsoftUserId = null,
        bool select = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        ArgumentException.ThrowIfNullOrWhiteSpace(uuid);
        ArgumentException.ThrowIfNullOrWhiteSpace(accessToken);

        var normalizedUuid = NormalizeUuid(uuid);
        lock (_syncLock)
        {
            var index = _accounts.FindIndex(a =>
                a.Type == McAccountType.Microsoft &&
                (string.Equals(a.Uuid, normalizedUuid, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(microsoftUserId) &&
                  string.Equals(a.MicrosoftUserId, microsoftUserId, StringComparison.OrdinalIgnoreCase))));

            var id = index >= 0 ? _accounts[index].Id : $"msa:{normalizedUuid}";
            var account = new McLauncherAccount(
                Id: id,
                Type: McAccountType.Microsoft,
                PlayerName: playerName.Trim(),
                Uuid: normalizedUuid,
                AccessToken: accessToken,
                RefreshToken: refreshToken ?? string.Empty,
                ExpiresAt: expiresAt,
                MicrosoftUserId: microsoftUserId);

            if (index >= 0)
                _accounts[index] = account;
            else
                _accounts.Add(account);

            if (select || SelectedAccountId is null)
                SelectedAccountId = account.Id;

            return account;
        }
    }

    public McLauncherAccount? RenameOfflineAccount(string accountId, string newPlayerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentException.ThrowIfNullOrWhiteSpace(newPlayerName);

        var trimmed = newPlayerName.Trim();
        lock (_syncLock)
        {
            var index = _accounts.FindIndex(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (index < 0 || _accounts[index].Type != McAccountType.Offline)
                return null;

            var updated = _accounts[index] with
            {
                PlayerName = trimmed,
                Uuid = ComputeOfflineUuid(trimmed)
            };
            _accounts[index] = updated;
            return updated;
        }
    }

    public bool SelectAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return false;

        lock (_syncLock)
        {
            if (!_accounts.Any(a => string.Equals(a.Id, accountId, StringComparison.Ordinal)))
                return false;
            SelectedAccountId = accountId;
            return true;
        }
    }

    public bool RemoveAccount(string accountId)
    {
        if (string.IsNullOrWhiteSpace(accountId))
            return false;

        lock (_syncLock)
        {
            var index = _accounts.FindIndex(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (index < 0)
                return false;

            _accounts.RemoveAt(index);
            if (string.Equals(SelectedAccountId, accountId, StringComparison.Ordinal))
                SelectedAccountId = _accounts.FirstOrDefault()?.Id;
            return true;
        }
    }

    public static string ComputeOfflineUuid(string playerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        var hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + playerName));
        hash[6] = (byte)((hash[6] & 0x0F) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return Convert.ToHexStringLower(hash);
    }

    private static string NormalizeUuid(string uuid) =>
        uuid.Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private void LoadFromJson(string json)
    {
        var doc = string.IsNullOrWhiteSpace(json)
            ? new PersistedAccountDocument()
            : JsonSerializer.Deserialize<PersistedAccountDocument>(json, _JsonOptions) ?? new PersistedAccountDocument();

        var loaded = new List<McLauncherAccount>(doc.Accounts.Count);
        foreach (var record in doc.Accounts)
        {
            var accessToken = record.Type == McAccountType.Microsoft && !string.IsNullOrEmpty(record.EncryptedAccessToken)
                ? SafeDecrypt(record.EncryptedAccessToken)
                : "0";
            var refreshToken = record.Type == McAccountType.Microsoft && !string.IsNullOrEmpty(record.EncryptedRefreshToken)
                ? SafeDecrypt(record.EncryptedRefreshToken)
                : string.Empty;

            loaded.Add(new McLauncherAccount(
                record.Id,
                record.Type,
                record.PlayerName,
                record.Uuid,
                accessToken,
                refreshToken,
                record.ExpiresAt,
                record.MicrosoftUserId));
        }

        lock (_syncLock)
        {
            _accounts.Clear();
            _accounts.AddRange(loaded);
            SelectedAccountId = loaded.Any(a => string.Equals(a.Id, doc.SelectedAccountId, StringComparison.Ordinal))
                ? doc.SelectedAccountId
                : loaded.FirstOrDefault()?.Id;
        }
    }

    private string SerializeToJson()
    {
        PersistedAccountDocument doc;
        lock (_syncLock)
        {
            doc = new PersistedAccountDocument
            {
                SelectedAccountId = SelectedAccountId,
                Accounts = _accounts.Select(static a => new PersistedAccountRecord
                {
                    Id = a.Id,
                    Type = a.Type,
                    PlayerName = a.PlayerName,
                    Uuid = a.Uuid,
                    EncryptedAccessToken = a.Type == McAccountType.Microsoft && !string.IsNullOrEmpty(a.AccessToken)
                        ? EncryptHelper.SecretEncrypt(a.AccessToken)
                        : string.Empty,
                    EncryptedRefreshToken = a.Type == McAccountType.Microsoft && !string.IsNullOrEmpty(a.RefreshToken)
                        ? EncryptHelper.SecretEncrypt(a.RefreshToken)
                        : string.Empty,
                    ExpiresAt = a.ExpiresAt,
                    MicrosoftUserId = a.MicrosoftUserId
                }).ToList()
            };
        }

        return JsonSerializer.Serialize(doc, _JsonOptions);
    }

    private static string SafeDecrypt(string encrypted)
    {
        try
        {
            return EncryptHelper.SecretDecrypt(encrypted);
        }
        catch
        {
            return string.Empty;
        }
    }
}
