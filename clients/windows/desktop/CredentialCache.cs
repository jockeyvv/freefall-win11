using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Freefall.Desktop
{
    internal sealed class CachedCredential
    {
        internal readonly string Provider, Model, Endpoint, Key;

        internal CachedCredential(string provider, string model, string endpoint, string key)
        {
            Provider = provider; Model = model; Endpoint = endpoint; Key = key;
        }
    }

    internal sealed class CredentialCache
    {
        private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("Freefall.Desktop.CredentialCache.v1");
        private readonly string path;

        internal CredentialCache(string path) { this.path = path; }

        internal static CredentialCache ForCurrentUser()
        {
            return new CredentialCache(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Freefall Desktop", "credential.dat"));
        }

        internal static bool CanRemember(string endpoint)
        {
            Uri uri;
            return Uri.TryCreate(endpoint, UriKind.Absolute, out uri) && string.IsNullOrEmpty(uri.UserInfo)
                && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback));
        }

        internal void Save(CachedCredential value)
        {
            if (string.IsNullOrWhiteSpace(value.Provider) || string.IsNullOrWhiteSpace(value.Model)
                || string.IsNullOrWhiteSpace(value.Key) || !CanRemember(value.Endpoint))
                throw new ArgumentException("Invalid credential configuration");

            byte[] plain;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(1);
                    writer.Write(value.Provider); writer.Write(value.Model); writer.Write(value.Endpoint); writer.Write(value.Key);
                }
                plain = stream.ToArray();
                Array.Clear(stream.GetBuffer(), 0, (int)stream.Length);
            }
            byte[] encrypted;
            try { encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser); }
            finally { Array.Clear(plain, 0, plain.Length); }

            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, encrypted);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal CachedCredential Load()
        {
            if (!File.Exists(path)) return null;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(plain), Encoding.UTF8))
                {
                    if (reader.ReadInt32() != 1) throw new InvalidDataException("Unsupported credential cache version");
                    var result = new CachedCredential(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());
                    if (!CanRemember(result.Endpoint)) throw new InvalidDataException("Invalid cached endpoint");
                    return result;
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal void Clear() { if (File.Exists(path)) File.Delete(path); }
    }
}
