using System.Text;
using System.Security.Cryptography;

namespace AudioQualityChecker.Services;

/// <summary>
/// Reads and writes the encrypted credential file shared by every front-end.
/// </summary>
/// <remarks>
/// The file is <c>Documents/AudioAuditor/session.dat</c>: newline-separated <c>key=value</c>
/// pairs, encrypted as one blob by <see cref="SecretProtection.Current"/>. On Windows that is
/// DPAPI, which is exactly what the WPF build writes, so both builds read the same file.
///
/// Secrets must never go in <c>options.txt</c>. That file is plaintext, and WPF deletes any
/// credential keys it finds there on every launch — so anything written there is both exposed
/// and short-lived.
/// </remarks>
public static class CredentialStore
{
    public sealed class Recovery
    {
        internal string Path { get; }
        internal byte[] Digest { get; }
        internal Recovery(string path, byte[] bytes) => (Path, Digest) = (path, SHA256.HashData(bytes));
    }

    public static event Action<Recovery?>? SaveFailed;
    public const string RecoveryPrompt = "The saved credentials cannot be decrypted. Back up the encrypted file and start a new store? You will need to enter your credentials again. Cancel to leave the file untouched.";
    public const string SaveError = "Credentials were not saved. Check file permissions and unlock your system keyring if necessary, then try again.";

    private sealed class UnreadableStore(Recovery? recovery) : IOException("The credential file cannot be decrypted.")
    {
        internal Recovery? Offer => recovery;
    }

    private static bool CanRecover(byte[] bytes)
    {
        if (SecretProtection.Current is KeyedAesProtector aes)
            return bytes.Length >= 29 && bytes[0] == 1 && aes.HasKey;
        // DPAPI version and provider identifier. Never copy unrecognized text to a backup.
        return OperatingSystem.IsWindows() && SecretProtection.Current is DpapiProtector
            && bytes.AsSpan().StartsWith(Convert.FromHexString("01000000D08C9DDF0115D1118C7A00C04FC297EB"));
    }

    public static bool TryRecover(Recovery offer) => SaveCore([], offer, out _);

    /// <summary>Keys this store owns. WPF writes exactly these (ThemeManager.Persistence.cs:355).</summary>
    public static readonly string[] Keys =
    {
        "LastFmApiKey", "LastFmApiSecret", "LastFmSessionKey", "LastFmUsername",
        "LibreFmApiKey", "LibreFmApiSecret", "LibreFmSessionKey", "LibreFmUsername",
        "ListenBrainzUserToken", "ListenBrainzUsername",
        "MalojaServerUrl", "MalojaApiKey", "MalojaUsername",
        "DiscordRpcClientId", "AcoustIdApiKey", "DiscogsToken", "FanartTvApiKey",
        "SpotifyClientId", "SpotifyClientSecret", "YouTubeApiKey", "CosmicApiKey",
        "OpenAiApiKey", "ResembleApiKey"
    };

    /// <summary>
    /// Credentials for services the app no longer uses. Never migrated or kept: every save drops
    /// them, and front-ends scrub them from the plaintext options file.
    /// </summary>
    public static readonly string[] RetiredKeys = { "SHLabsCustomApiKey" };

    /// <summary>Removes any retired credential still in the store. Cheap when there is none.</summary>
    public static void PurgeRetired()
    {
        if (Load().Keys.Any(k => RetiredKeys.Contains(k, StringComparer.Ordinal)))
            Save(Array.Empty<KeyValuePair<string, string>>());
    }

    public static string FilePath => ResolvePath();

    private static string ResolvePath()
    {
        var overrideFile = Environment.GetEnvironmentVariable("AUDIOAUDITOR_SENSITIVE_FILE");
        if (!string.IsNullOrWhiteSpace(overrideFile))
        {
            try { return Path.GetFullPath(Environment.ExpandEnvironmentVariables(overrideFile)); }
            catch { /* unusable override; fall through to the default */ }
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "AudioAuditor",
            "session.dat");
    }

    /// <summary>
    /// Loads every stored credential. Returns an empty map when the file is missing or cannot
    /// be decrypted — a machine change or a different user account is not an error worth
    /// crashing over, it just means there is nothing to restore.
    /// </summary>
    public static Dictionary<string, string> Load()
    {
        try { return ReadExisting(FilePath); }
        catch (IOException) { return new(StringComparer.Ordinal); }
        catch (UnauthorizedAccessException) { return new(StringComparer.Ordinal); }
    }

    private static Dictionary<string, string> ReadExisting(string path)
        => ReadExisting(path, out _);

    private static Dictionary<string, string> ReadExisting(string path, out bool encrypted)
    {
        encrypted = false;
        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        try
        {
            var raw = File.ReadAllBytes(path);
            var decrypted = SecretProtection.Current.Unprotect(raw);

            string? content;
            if (decrypted != null)
            {
                encrypted = true;
                content = Encoding.UTF8.GetString(decrypted);
            }
            else
            {
                // Pre-encryption files were plaintext. WPF still accepts them, so this must too,
                // or upgrading through the Avalonia build would silently lose the credentials.
                //
                // Undecryptable bytes are far more often an encrypted file from another machine
                // or user account than a legacy file, and those bytes will still contain a stray
                // '=' often enough to parse into nonsense "credentials". So the fallback only
                // applies when the content actually looks like the old key=value format.
                content = Encoding.UTF8.GetString(raw);
                if (!LooksLikeLegacyPlaintext(content))
                    throw new UnreadableStore(CanRecover(raw) ? new Recovery(path, raw) : null);
            }

            foreach (var line in content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = line.TrimEnd('\r').Split('=', 2);
                if (pair.Length == 2)
                    values[pair[0]] = pair[1];
            }
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }

        return values;
    }

    /// <summary>
    /// Whether <paramref name="content"/> is plausibly an old plaintext session file: printable
    /// text throughout, and every non-blank line in <c>key=value</c> form with a key that could
    /// be an identifier. Ciphertext and random bytes fail on the first control character.
    /// </summary>
    public static bool LooksLikeLegacyPlaintext(string content)
    {
        bool sawPair = false;

        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            int split = line.IndexOf('=');
            if (split <= 0) return false;

            var key = line[..split];
            foreach (var c in key)
                if (!char.IsLetterOrDigit(c) && c != '_' && c != '.')
                    return false;

            // Values are opaque, but a control character means this was never text.
            foreach (var c in line.AsSpan(split + 1))
                if (char.IsControl(c))
                    return false;

            sawPair = true;
        }

        return sawPair;
    }

    /// <summary>
    /// Writes the given credentials, merging over whatever is already stored so a front-end
    /// that knows fewer keys cannot wipe the rest — the same rule as
    /// <see cref="OptionsFileStore"/>, learned the same way.
    /// </summary>
    public static void Save(IEnumerable<KeyValuePair<string, string>> values)
        => TrySave(values);

    /// <summary>Returns false without replacing existing credentials when reading or saving fails.</summary>
    public static bool TrySave(IEnumerable<KeyValuePair<string, string>> values)
    {
        if (SaveCore(values, null, out var offer)) return true;
        SaveFailed?.Invoke(offer);
        return false;
    }

    private static bool SaveCore(IEnumerable<KeyValuePair<string, string>> values, Recovery? recovery, out Recovery? offer)
    {
        offer = null;
        string? temp = null;
        try
        {
            var path = FilePath;
            using var transaction = SharedFileWriteLock.Acquire(path);
            bool encryptedExisting = false;
            Dictionary<string, string> merged;
            byte[]? original = null;
            if (recovery == null) merged = ReadExisting(path, out encryptedExisting);
            else
            {
                if (path != recovery.Path || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
                original = File.ReadAllBytes(path);
                if (!SHA256.HashData(original).AsSpan().SequenceEqual(recovery.Digest) || !CanRecover(original)
                    || SecretProtection.Current.Unprotect(original) != null) return false;
                string backup = path + "." + Guid.NewGuid().ToString("N") + ".bak";
                using (var output = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(original);
                    output.Flush(true);
                }
                if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original)) return false;
                merged = new(StringComparer.Ordinal);
            }
            bool changed = !encryptedExisting;
            foreach (var pair in values)
            {
                string value = pair.Value ?? "";
                changed |= !merged.TryGetValue(pair.Key, out var existing) || existing != value;
                merged[pair.Key] = value;
            }
            foreach (var retired in RetiredKeys)
                changed |= merged.Remove(retired);

            if (!changed) return true;

            // Keep WPF's key order so the decrypted bytes stay comparable between builds.
            var ordered = Keys.Where(merged.ContainsKey).Select(k => $"{k}={merged[k]}").ToList();
            ordered.AddRange(merged.Keys
                .Where(k => !Keys.Contains(k))
                .OrderBy(k => k, StringComparer.Ordinal)
                .Select(k => $"{k}={merged[k]}"));

            var plaintext = Encoding.UTF8.GetBytes(string.Join("\n", ordered));
            var encrypted = SecretProtection.Current is KeyedAesProtector aes
                ? aes.Protect(plaintext, allowCreate: original == null && !encryptedExisting)
                : SecretProtection.Current.Protect(plaintext);

            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            // Write via a temp file so an interrupted save cannot leave a half-written blob
            // that decrypts to nothing.
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                output.Write(encrypted);
            if (original != null)
            {
                byte[]? check = SecretProtection.Current.Unprotect(File.ReadAllBytes(temp));
                if (check == null || !check.AsSpan().SequenceEqual(plaintext)
                    || !File.ReadAllBytes(path).AsSpan().SequenceEqual(original)) return false;
            }
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (UnreadableStore error) { offer = error.Offer; return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
        finally
        {
            if (temp != null)
                try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
