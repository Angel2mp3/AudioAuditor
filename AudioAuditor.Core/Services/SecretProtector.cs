using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AudioQualityChecker.Services;

/// <summary>
/// Encrypts and decrypts the credential blob at rest, using whatever the host OS provides.
/// </summary>
public interface ISecretProtector
{
    /// <summary>Short name of the mechanism in use, for diagnostics.</summary>
    string Mechanism { get; }

    byte[] Protect(byte[] plaintext);

    /// <summary>Returns null when the blob cannot be decrypted (wrong user, key gone, corrupt).</summary>
    byte[]? Unprotect(byte[] ciphertext);
}

/// <summary>
/// Picks the protector for the running platform.
/// </summary>
/// <remarks>
/// Windows uses DPAPI over the whole file, which is byte-for-byte what the WPF build writes
/// (Services/ThemeManager.Persistence.cs:379) — the two builds must be able to read each
/// other's session.dat, so that format is fixed and cannot be "improved" here.
///
/// The other platforms have no DPAPI. They keep a random 32-byte master key in the OS
/// keychain and encrypt the file with AES-GCM under it: the keychain holds one small secret
/// instead of the whole blob, which is what its APIs are shaped for.
/// </remarks>
public static class SecretProtection
{
    private static ISecretProtector? _instance;

    public static ISecretProtector Current => _instance ??= Create();

    /// <summary>Overrides the protector. Test seam only.</summary>
    internal static void SetForTesting(ISecretProtector? protector) => _instance = protector;

    private static ISecretProtector Create()
    {
        // OperatingSystem.IsWindows rather than RuntimeInformation so the platform analyser
        // can see that the DPAPI calls below are guarded.
        if (OperatingSystem.IsWindows())
            return new DpapiProtector();

        if (OperatingSystem.IsMacOS())
            return new KeyedAesProtector(new MacKeychainKeyStore());

        return new KeyedAesProtector(new LibSecretKeyStore());
    }
}

/// <summary>Windows DPAPI, current-user scope. Same call the WPF build makes.</summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class DpapiProtector : ISecretProtector
{
    public string Mechanism => "DPAPI (CurrentUser)";

    public byte[] Protect(byte[] plaintext) =>
        ProtectedData.Protect(plaintext, null, DataProtectionScope.CurrentUser);

    public byte[]? Unprotect(byte[] ciphertext)
    {
        try { return ProtectedData.Unprotect(ciphertext, null, DataProtectionScope.CurrentUser); }
        catch { return null; }
    }
}

/// <summary>Stores and retrieves the one master key the non-Windows protector needs.</summary>
internal interface IMasterKeyStore
{
    string Name { get; }

    /// <summary>Returns the stored key, or null when none has been stored yet.</summary>
    byte[]? Load();

    void Store(byte[] key);
}

/// <summary>
/// AES-GCM under a master key held by the OS keychain.
/// Layout: [1 byte version][12 byte nonce][16 byte tag][ciphertext].
/// </summary>
internal sealed class KeyedAesProtector : ISecretProtector
{
    private const byte FormatVersion = 1;
    private const int NonceLength = 12;   // AesGcm.NonceByteSizes.MaxSize
    private const int TagLength = 16;     // AesGcm.TagByteSizes.MaxSize
    private const int KeyLength = 32;

    private readonly IMasterKeyStore _keyStore;

    public KeyedAesProtector(IMasterKeyStore keyStore) => _keyStore = keyStore;

    public string Mechanism => $"AES-GCM ({_keyStore.Name})";

    internal bool HasKey => _keyStore.Load() is { Length: KeyLength };

    public byte[] Protect(byte[] plaintext) => Protect(plaintext, allowCreate: true);

    internal byte[] Protect(byte[] plaintext, bool allowCreate)
    {
        var key = _keyStore.Load();
        if (key is not { Length: KeyLength })
        {
            if (!allowCreate) throw new CryptographicException("The credential key is unavailable.");
            key = RandomNumberGenerator.GetBytes(KeyLength);
            _keyStore.Store(key);
        }

        var nonce = RandomNumberGenerator.GetBytes(NonceLength);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagLength];

        using (var aes = new AesGcm(key, TagLength))
            aes.Encrypt(nonce, plaintext, ciphertext, tag);

        var output = new byte[1 + NonceLength + TagLength + ciphertext.Length];
        output[0] = FormatVersion;
        nonce.CopyTo(output, 1);
        tag.CopyTo(output, 1 + NonceLength);
        ciphertext.CopyTo(output, 1 + NonceLength + TagLength);
        return output;
    }

    public byte[]? Unprotect(byte[] ciphertext)
    {
        if (ciphertext.Length < 1 + NonceLength + TagLength) return null;
        if (ciphertext[0] != FormatVersion) return null;

        var key = _keyStore.Load();
        if (key is not { Length: KeyLength }) return null;

        var nonce = ciphertext.AsSpan(1, NonceLength);
        var tag = ciphertext.AsSpan(1 + NonceLength, TagLength);
        var body = ciphertext.AsSpan(1 + NonceLength + TagLength);
        var plaintext = new byte[body.Length];

        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, body, tag, plaintext);
            return plaintext;
        }
        catch (CryptographicException)
        {
            // Wrong key or tampered file. Indistinguishable on purpose.
            return null;
        }
    }
}

/// <summary>
/// Linux Secret Service, via libsecret. Lands in GNOME Keyring / KWallet depending on the
/// desktop; both implement the same D-Bus interface behind this library.
/// </summary>
internal sealed class LibSecretKeyStore : IMasterKeyStore
{
    public string Name => "libsecret";

    // libsecret requires a real schema; null schemas fail before contacting the keyring.
    private const string SchemaName = "com.angelsoftware.AudioAuditor";
    private const string AttributeKey = "purpose";
    private const string AttributeValue = "credential-store-master-key";
    private const string Label = "AudioAuditor credential store";

    public byte[]? Load()
    {
        try
        {
            var schema = CreateSchema();
            try
            {
                var ptr = secret_password_lookup_sync(schema, IntPtr.Zero, out var error,
                    AttributeKey, AttributeValue, IntPtr.Zero);
                try
                {
                    if (error != IntPtr.Zero || ptr == IntPtr.Zero) return null;
                    var encoded = Marshal.PtrToStringUTF8(ptr);
                    return string.IsNullOrEmpty(encoded) ? null : Convert.FromBase64String(encoded);
                }
                finally
                {
                    if (ptr != IntPtr.Zero) secret_password_free(ptr);
                    if (error != IntPtr.Zero) g_error_free(error);
                }
            }
            finally { secret_schema_unref(schema); }
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
        catch (FormatException) { return null; }
    }

    public void Store(byte[] key)
    {
        try
        {
            var schema = CreateSchema();
            try
            {
                bool stored = secret_password_store_sync(schema, "default", Label, Convert.ToBase64String(key),
                    IntPtr.Zero, out var error, AttributeKey, AttributeValue, IntPtr.Zero);
                try
                {
                    if (!stored || error != IntPtr.Zero)
                        throw new CryptographicException("Unlock the Secret Service keyring before saving credentials.");
                }
                finally { if (error != IntPtr.Zero) g_error_free(error); }
            }
            finally { secret_schema_unref(schema); }
        }
        catch (DllNotFoundException ex) { throw new CryptographicException("Install libsecret and an unlocked Secret Service keyring to save credentials.", ex); }
        catch (EntryPointNotFoundException ex) { throw new CryptographicException("The installed libsecret cannot store credentials.", ex); }
    }

    private static IntPtr CreateSchema()
    {
        var schema = secret_schema_new(SchemaName, 0, AttributeKey, 0, IntPtr.Zero);
        if (schema == IntPtr.Zero) throw new CryptographicException("The credential schema could not be initialized.");
        return schema;
    }

    [DllImport("libsecret-1.so.0", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
    private static extern IntPtr secret_schema_new(string name, int flags, string attributeName, int attributeType, IntPtr terminator);

    [DllImport("libsecret-1.so.0")]
    private static extern void secret_schema_unref(IntPtr schema);

    [DllImport("libglib-2.0.so.0")]
    private static extern void g_error_free(IntPtr error);

    [DllImport("libsecret-1.so.0", CharSet = CharSet.Ansi)]
    private static extern IntPtr secret_password_lookup_sync(
        IntPtr schema, IntPtr cancellable, out IntPtr error,
        string attr1Name, string attr1Value, IntPtr terminator);

    [DllImport("libsecret-1.so.0", CharSet = CharSet.Ansi)]
    private static extern bool secret_password_store_sync(
        IntPtr schema, string collection, string label, string password,
        IntPtr cancellable, out IntPtr error,
        string attr1Name, string attr1Value, IntPtr terminator);

    [DllImport("libsecret-1.so.0")]
    private static extern void secret_password_free(IntPtr password);
}

/// <summary>macOS Keychain Services, generic password item.</summary>
internal sealed class MacKeychainKeyStore(IntPtr keychain = default) : IMasterKeyStore
{
    public string Name => "Keychain";

    private const string Service = "com.angelsoftware.AudioAuditor";
    private const string Account = "credential-store-master-key";

    private const int ErrSecSuccess = 0;

    public byte[]? Load()
    {
        try
        {
            var service = Encoding.UTF8.GetBytes(Service);
            var account = Encoding.UTF8.GetBytes(Account);

            var status = SecKeychainFindGenericPassword(
                keychain,
                (uint)service.Length, service,
                (uint)account.Length, account,
                out var length, out var data, IntPtr.Zero);

            if (status != ErrSecSuccess || data == IntPtr.Zero) return null;

            try
            {
                var key = new byte[length];
                Marshal.Copy(data, key, 0, (int)length);
                return key;
            }
            finally
            {
                SecKeychainItemFreeContent(IntPtr.Zero, data);
            }
        }
        catch (DllNotFoundException) { return null; }
        catch (EntryPointNotFoundException) { return null; }
    }

    public void Store(byte[] key)
    {
        try
        {
            var service = Encoding.UTF8.GetBytes(Service);
            var account = Encoding.UTF8.GetBytes(Account);

            var status = SecKeychainAddGenericPassword(
                keychain,
                (uint)service.Length, service,
                (uint)account.Length, account,
                (uint)key.Length, key, IntPtr.Zero);

            // A duplicate can be an existing key that was unreadable. Replacing it would
            // make any credentials encrypted with that key permanently unreadable.
            if (status != ErrSecSuccess)
                throw new CryptographicException($"The macOS Keychain could not store the master key (status {status}).");
        }
        catch (DllNotFoundException ex) { throw new CryptographicException("The macOS Keychain is unavailable.", ex); }
        catch (EntryPointNotFoundException ex) { throw new CryptographicException("The macOS Keychain is unavailable.", ex); }
    }

    private const string SecurityFramework =
        "/System/Library/Frameworks/Security.framework/Security";

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainFindGenericPassword(
        IntPtr keychain,
        uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName,
        out uint passwordLength, out IntPtr passwordData, IntPtr itemRef);

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainAddGenericPassword(
        IntPtr keychain,
        uint serviceNameLength, byte[] serviceName,
        uint accountNameLength, byte[] accountName,
        uint passwordLength, byte[] passwordData, IntPtr itemRef);

    [DllImport(SecurityFramework)]
    private static extern int SecKeychainItemFreeContent(IntPtr attrList, IntPtr data);
}
