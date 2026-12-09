using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PCL.Core.Utils.Secret;

/// <summary>
/// macOS Keychain 后端抽象，便于在跨平台测试中注入内存替身。
/// </summary>
public interface IMacKeychainBackend
{
    bool TryReadGenericPassword(string service, string account, out byte[]? secret);
    bool WriteGenericPassword(string service, string account, byte[] secret);
    bool DeleteGenericPassword(string service, string account);
}

/// <summary>
/// 基于 macOS Security.framework 与 CoreFoundation.framework 的真实 Keychain 实现。
/// </summary>
public sealed unsafe partial class SecurityFrameworkKeychainBackend : IMacKeychainBackend
{
    private const string CoreFoundationLib = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string SecurityLib = "/System/Library/Frameworks/Security.framework/Security";
    private const uint CfStringEncodingUtf8 = 0x08000100u;
    private const int ErrSecSuccess = 0;
    private const int ErrSecDuplicateItem = -25299;
    private const int ErrSecItemNotFound = -25300;

    private sealed record FrameworkSymbols(
        nint CfBooleanTrue,
        nint CfDictKeyCallBacks,
        nint CfDictValueCallBacks,
        nint SecClass,
        nint SecClassGenericPassword,
        nint SecAttrService,
        nint SecAttrAccount,
        nint SecValueData,
        nint SecReturnData,
        nint SecMatchLimit,
        nint SecMatchLimitOne);

    private static readonly Lazy<FrameworkSymbols?> _Symbols = new(_LoadSymbols);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFStringCreateWithCString(nint alloc, byte* cStr, uint encoding);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataCreate(nint allocator, byte* bytes, nint length);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDataGetLength(nint theData);

    [LibraryImport(CoreFoundationLib)]
    private static partial byte* CFDataGetBytePtr(nint theData);

    [LibraryImport(CoreFoundationLib)]
    private static partial nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keyCallBacks, nint valueCallBacks);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFDictionarySetValue(nint theDict, nint key, nint value);

    [LibraryImport(CoreFoundationLib)]
    private static partial void CFRelease(nint cf);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemCopyMatching(nint query, nint* result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemAdd(nint attributes, nint* result);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemUpdate(nint query, nint attributesToUpdate);

    [LibraryImport(SecurityLib)]
    private static partial int SecItemDelete(nint query);

    public bool TryReadGenericPassword(string service, string account, out byte[]? secret)
    {
        secret = null;
        if (!OperatingSystem.IsMacOS()) return false;
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return false;

        var sym = _Symbols.Value;
        if (sym is null) return false;

        nint cfService = 0, cfAccount = 0, query = 0, resultData = 0;
        try
        {
            cfService = _CreateCfString(service);
            cfAccount = _CreateCfString(account);
            query = CFDictionaryCreateMutable(0, 0, sym.CfDictKeyCallBacks, sym.CfDictValueCallBacks);
            if (cfService == 0 || cfAccount == 0 || query == 0) return false;

            CFDictionarySetValue(query, sym.SecClass, sym.SecClassGenericPassword);
            CFDictionarySetValue(query, sym.SecAttrService, cfService);
            CFDictionarySetValue(query, sym.SecAttrAccount, cfAccount);
            CFDictionarySetValue(query, sym.SecReturnData, sym.CfBooleanTrue);
            CFDictionarySetValue(query, sym.SecMatchLimit, sym.SecMatchLimitOne);

            var status = SecItemCopyMatching(query, &resultData);
            if (status != ErrSecSuccess || resultData == 0) return false;

            var len = (int)CFDataGetLength(resultData);
            if (len < 0) return false;
            var ptr = CFDataGetBytePtr(resultData);
            if (ptr is null && len > 0) return false;

            var bytes = new byte[len];
            if (len > 0)
                new ReadOnlySpan<byte>(ptr, len).CopyTo(bytes);
            secret = bytes;
            return true;
        }
        catch
        {
            secret = null;
            return false;
        }
        finally
        {
            _Release(resultData);
            _Release(query);
            _Release(cfAccount);
            _Release(cfService);
        }
    }

    public bool WriteGenericPassword(string service, string account, byte[] secret)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account) || secret is null) return false;

        var sym = _Symbols.Value;
        if (sym is null) return false;

        nint cfService = 0, cfAccount = 0, cfData = 0, addAttrs = 0, query = 0, updateAttrs = 0;
        try
        {
            cfService = _CreateCfString(service);
            cfAccount = _CreateCfString(account);
            fixed (byte* secretPtr = secret)
                cfData = CFDataCreate(0, secretPtr, secret.Length);

            addAttrs = CFDictionaryCreateMutable(0, 0, sym.CfDictKeyCallBacks, sym.CfDictValueCallBacks);
            if (cfService == 0 || cfAccount == 0 || cfData == 0 || addAttrs == 0) return false;

            CFDictionarySetValue(addAttrs, sym.SecClass, sym.SecClassGenericPassword);
            CFDictionarySetValue(addAttrs, sym.SecAttrService, cfService);
            CFDictionarySetValue(addAttrs, sym.SecAttrAccount, cfAccount);
            CFDictionarySetValue(addAttrs, sym.SecValueData, cfData);

            var status = SecItemAdd(addAttrs, null);
            if (status == ErrSecSuccess) return true;
            if (status != ErrSecDuplicateItem) return false;

            query = CFDictionaryCreateMutable(0, 0, sym.CfDictKeyCallBacks, sym.CfDictValueCallBacks);
            updateAttrs = CFDictionaryCreateMutable(0, 0, sym.CfDictKeyCallBacks, sym.CfDictValueCallBacks);
            if (query == 0 || updateAttrs == 0) return false;

            CFDictionarySetValue(query, sym.SecClass, sym.SecClassGenericPassword);
            CFDictionarySetValue(query, sym.SecAttrService, cfService);
            CFDictionarySetValue(query, sym.SecAttrAccount, cfAccount);
            CFDictionarySetValue(updateAttrs, sym.SecValueData, cfData);

            return SecItemUpdate(query, updateAttrs) == ErrSecSuccess;
        }
        catch
        {
            return false;
        }
        finally
        {
            _Release(updateAttrs);
            _Release(query);
            _Release(addAttrs);
            _Release(cfData);
            _Release(cfAccount);
            _Release(cfService);
        }
    }

    public bool DeleteGenericPassword(string service, string account)
    {
        if (!OperatingSystem.IsMacOS()) return false;
        if (string.IsNullOrEmpty(service) || string.IsNullOrEmpty(account)) return false;

        var sym = _Symbols.Value;
        if (sym is null) return false;

        nint cfService = 0, cfAccount = 0, query = 0;
        try
        {
            cfService = _CreateCfString(service);
            cfAccount = _CreateCfString(account);
            query = CFDictionaryCreateMutable(0, 0, sym.CfDictKeyCallBacks, sym.CfDictValueCallBacks);
            if (cfService == 0 || cfAccount == 0 || query == 0) return false;

            CFDictionarySetValue(query, sym.SecClass, sym.SecClassGenericPassword);
            CFDictionarySetValue(query, sym.SecAttrService, cfService);
            CFDictionarySetValue(query, sym.SecAttrAccount, cfAccount);

            var status = SecItemDelete(query);
            return status is ErrSecSuccess or ErrSecItemNotFound;
        }
        catch
        {
            return false;
        }
        finally
        {
            _Release(query);
            _Release(cfAccount);
            _Release(cfService);
        }
    }

    private static nint _CreateCfString(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value + '\0');
        fixed (byte* ptr = utf8)
            return CFStringCreateWithCString(0, ptr, CfStringEncodingUtf8);
    }

    private static void _Release(nint cf)
    {
        if (cf != 0) CFRelease(cf);
    }

    private static FrameworkSymbols? _LoadSymbols()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (!NativeLibrary.TryLoad(CoreFoundationLib, out var cfHandle) ||
            !NativeLibrary.TryLoad(SecurityLib, out var secHandle))
        {
            return null;
        }

        if (!_TryReadCfRef(cfHandle, "kCFBooleanTrue", out var cfBooleanTrue) ||
            !NativeLibrary.TryGetExport(cfHandle, "kCFTypeDictionaryKeyCallBacks", out var cfDictKeyCallBacks) ||
            !NativeLibrary.TryGetExport(cfHandle, "kCFTypeDictionaryValueCallBacks", out var cfDictValueCallBacks) ||
            !_TryReadCfRef(secHandle, "kSecClass", out var secClass) ||
            !_TryReadCfRef(secHandle, "kSecClassGenericPassword", out var secClassGenericPassword) ||
            !_TryReadCfRef(secHandle, "kSecAttrService", out var secAttrService) ||
            !_TryReadCfRef(secHandle, "kSecAttrAccount", out var secAttrAccount) ||
            !_TryReadCfRef(secHandle, "kSecValueData", out var secValueData) ||
            !_TryReadCfRef(secHandle, "kSecReturnData", out var secReturnData) ||
            !_TryReadCfRef(secHandle, "kSecMatchLimit", out var secMatchLimit) ||
            !_TryReadCfRef(secHandle, "kSecMatchLimitOne", out var secMatchLimitOne))
        {
            return null;
        }

        return new FrameworkSymbols(
            cfBooleanTrue,
            cfDictKeyCallBacks,
            cfDictValueCallBacks,
            secClass,
            secClassGenericPassword,
            secAttrService,
            secAttrAccount,
            secValueData,
            secReturnData,
            secMatchLimit,
            secMatchLimitOne);
    }

    private static bool _TryReadCfRef(nint libraryHandle, string symbolName, out nint cfRef)
    {
        cfRef = 0;
        if (!NativeLibrary.TryGetExport(libraryHandle, symbolName, out var symbolAddr) || symbolAddr == 0)
            return false;
        cfRef = Marshal.ReadIntPtr(symbolAddr);
        return cfRef != 0;
    }
}

/// <summary>
/// 基于 macOS Keychain 托管 32 字节主密钥 + AES-256-GCM 加解密的平台密钥保护器。
/// </summary>
public sealed class MacOsKeychainSecretProtector : IPlatformSecretProtector
{
    public const string DefaultServiceName = "com.pclmoon.launcher";
    public const string DefaultAccountName = "master-key-v1";
    private const int MasterKeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private static readonly byte[] _AssociatedData = "PCL-MOON|MacOsKeychain|v1"u8.ToArray();

    private readonly IMacKeychainBackend _backend;
    private readonly string _serviceName;
    private readonly string _accountName;
    private readonly object _keyLock = new();
    private byte[]? _cachedMasterKey;

    public MacOsKeychainSecretProtector(
        IMacKeychainBackend? backend = null,
        string serviceName = DefaultServiceName,
        string accountName = DefaultAccountName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountName);
        _backend = backend ?? new SecurityFrameworkKeychainBackend();
        _serviceName = serviceName;
        _accountName = accountName;
    }

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var masterKey = _GetOrCreateMasterKey();
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(masterKey, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag, _AssociatedData);

        var output = new byte[NonceSize + TagSize + cipher.Length];
        nonce.CopyTo(output, 0);
        tag.CopyTo(output, NonceSize);
        cipher.CopyTo(output, NonceSize + TagSize);
        return output;
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        if (protectedData.Length < NonceSize + TagSize)
            throw new CryptographicException("Protected key payload is too short.");

        var masterKey = _GetExistingMasterKey();
        var span = protectedData.AsSpan();
        var nonce = span[..NonceSize];
        var tag = span.Slice(NonceSize, TagSize);
        var cipher = span[(NonceSize + TagSize)..];
        var plaintext = new byte[cipher.Length];
        using var aes = new AesGcm(masterKey, TagSize);
        aes.Decrypt(nonce, cipher, tag, plaintext, _AssociatedData);
        return plaintext;
    }

    internal void ResetCache()
    {
        lock (_keyLock) _cachedMasterKey = null;
    }

    private byte[] _GetExistingMasterKey()
    {
        lock (_keyLock)
        {
            if (_cachedMasterKey is { Length: MasterKeySize })
                return _cachedMasterKey;

            if (_backend.TryReadGenericPassword(_serviceName, _accountName, out var existing) &&
                existing is { Length: MasterKeySize })
            {
                _cachedMasterKey = existing;
                return existing;
            }
        }
        throw new CryptographicException("macOS Keychain master key is unavailable.");
    }

    private byte[] _GetOrCreateMasterKey()
    {
        lock (_keyLock)
        {
            if (_cachedMasterKey is { Length: MasterKeySize })
                return _cachedMasterKey;

            if (_backend.TryReadGenericPassword(_serviceName, _accountName, out var existing) &&
                existing is { Length: MasterKeySize })
            {
                _cachedMasterKey = existing;
                return existing;
            }

            var generated = new byte[MasterKeySize];
            RandomNumberGenerator.Fill(generated);
            if (!_backend.WriteGenericPassword(_serviceName, _accountName, generated))
            {
                CryptographicOperations.ZeroMemory(generated);
                throw new CryptographicException("Failed to persist master key in macOS Keychain.");
            }

            _cachedMasterKey = generated;
            return generated;
        }
    }
}

/// <summary>
/// 组合主保护器与回退保护器；当主保护器不可用或失败时自动回退并标记来源字节。
/// </summary>
public sealed class FallbackSecretProtector : IPlatformSecretProtector
{
    private const byte TagPrimary = 0x01;
    private const byte TagFallback = 0x02;

    private readonly IPlatformSecretProtector _primary;
    private readonly IPlatformSecretProtector _fallback;

    public bool IsUsingFallback { get; private set; }

    public FallbackSecretProtector(IPlatformSecretProtector primary, IPlatformSecretProtector fallback)
    {
        ArgumentNullException.ThrowIfNull(primary);
        ArgumentNullException.ThrowIfNull(fallback);
        _primary = primary;
        _fallback = fallback;
    }

    public byte[] Protect(byte[] plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        try
        {
            var payload = _primary.Protect(plaintext);
            IsUsingFallback = false;
            return _Prefix(TagPrimary, payload);
        }
        catch
        {
            var payload = _fallback.Protect(plaintext);
            IsUsingFallback = true;
            return _Prefix(TagFallback, payload);
        }
    }

    public byte[] Unprotect(byte[] protectedData)
    {
        ArgumentNullException.ThrowIfNull(protectedData);
        if (protectedData.Length < 2)
            throw new CryptographicException("Protected key payload is too short.");

        var tag = protectedData[0];
        var inner = protectedData[1..];
        if (tag == TagPrimary)
        {
            IsUsingFallback = false;
            return _primary.Unprotect(inner);
        }
        if (tag == TagFallback)
        {
            IsUsingFallback = true;
            return _fallback.Unprotect(inner);
        }

        // 兼容未带前缀的早期密文
        try
        {
            IsUsingFallback = false;
            return _primary.Unprotect(protectedData);
        }
        catch
        {
            IsUsingFallback = true;
            return _fallback.Unprotect(protectedData);
        }
    }

    private static byte[] _Prefix(byte tag, byte[] payload)
    {
        var result = new byte[1 + payload.Length];
        result[0] = tag;
        payload.CopyTo(result, 1);
        return result;
    }
}
