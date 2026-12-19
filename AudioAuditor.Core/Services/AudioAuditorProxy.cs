using System;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace AudioQualityChecker.Services
{
    /// <summary>
    /// Compatibility surface for the retired hosted upload service.
    /// </summary>
    public static class AudioAuditorProxy
    {
        public static bool IsConfigured => false;

        /// <summary>
        /// A random ID persisted under AppData. It is not derived from the machine or user name, so
        /// it identifies an install to the proxy's rate limiter and nothing else.
        /// </summary>
        public static string GetOrCreateInstallId()
        {
            try
            {
                string dir = AppPaths.AppDataDirectory;
                string idFile = Path.Combine(dir, "install_id.txt");
                if (File.Exists(idFile))
                {
                    string existing = File.ReadAllText(idFile).Trim();
                    if (!string.IsNullOrEmpty(existing) && existing.Length >= 32)
                        return existing;
                }

                string id = Guid.NewGuid().ToString("N");
                Directory.CreateDirectory(dir);
                File.WriteAllText(idFile, id);
                return id;
            }
            catch
            {
                // Fallback: random ID (not persisted)
                return Guid.NewGuid().ToString("N");
            }
        }

        /// <summary>
        /// Hosted upload signing is no longer supported.
        /// </summary>
        internal static void AddProxyIdentity(MultipartFormDataContent form, string filePath)
        {
            throw new NotSupportedException("The hosted audio-upload service has been retired.");
        }

        internal static string ComputeFileHash(string filePath)
        {
            using var stream = File.OpenRead(filePath);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
    }
}
