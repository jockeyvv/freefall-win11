using System;
using System.Collections.Generic;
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

    internal sealed class ConnectionSettings
    {
        internal string ActiveProvider = string.Empty;
        internal readonly Dictionary<string, CachedCredential> Profiles = new Dictionary<string, CachedCredential>(StringComparer.Ordinal);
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

        internal static bool IsValidEndpoint(string endpoint)
        {
            Uri uri;
            return Uri.TryCreate(endpoint, UriKind.Absolute, out uri) && !string.IsNullOrEmpty(uri.Host) && string.IsNullOrEmpty(uri.UserInfo)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
        }

        internal static string NormalizeEndpoint(string endpoint) { return (endpoint ?? string.Empty).Trim().TrimEnd('/'); }

        internal void Save(ConnectionSettings settings)
        {
            foreach (var value in settings.Profiles.Values)
                if (string.IsNullOrWhiteSpace(value.Provider) || string.IsNullOrWhiteSpace(value.Model) ||
                    (!string.IsNullOrEmpty(value.Endpoint) && !IsValidEndpoint(value.Endpoint)))
                    throw new ArgumentException("Invalid credential configuration");

            byte[] plain;
            using (var stream = new MemoryStream())
            {
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(3);
                    writer.Write(settings.ActiveProvider ?? string.Empty);
                    writer.Write(settings.Profiles.Count);
                    foreach (var value in settings.Profiles.Values)
                    {
                        writer.Write(value.Provider); writer.Write(value.Model); writer.Write(value.Endpoint); writer.Write(value.Key);
                    }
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

        internal ConnectionSettings Load()
        {
            var settings = new ConnectionSettings();
            if (!File.Exists(path)) return settings;
            var plain = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(plain), Encoding.UTF8))
                {
                    var version = reader.ReadInt32();
                    if (version == 1)
                    {
                        var previous = new CachedCredential(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());
                        if (!IsValidEndpoint(previous.Endpoint)) throw new InvalidDataException("Invalid cached endpoint");
                        settings.ActiveProvider = previous.Provider;
                        settings.Profiles.Add(previous.Provider, previous);
                    }
                    else if (version == 2 || version == 3)
                    {
                        settings.ActiveProvider = reader.ReadString();
                        var count = reader.ReadInt32();
                        if (count < 0 || count > 64) throw new InvalidDataException("Invalid profile count");
                        for (var i = 0; i < count; i++)
                        {
                            var profile = new CachedCredential(reader.ReadString(), reader.ReadString(), reader.ReadString(), reader.ReadString());
                            // Version 2 kept an HTTP consent bit. The saved
                            // address and key remain valid when migrating it.
                            if (version == 2) reader.ReadBoolean();
                            if (!string.IsNullOrEmpty(profile.Endpoint) && !IsValidEndpoint(profile.Endpoint)) throw new InvalidDataException("Invalid cached endpoint");
                            settings.Profiles.Add(profile.Provider, profile);
                        }
                    }
                    else throw new InvalidDataException("Unsupported credential cache version");
                    return settings;
                }
            }
            finally { Array.Clear(plain, 0, plain.Length); }
        }

        internal void Clear() { if (File.Exists(path)) File.Delete(path); }
    }
}
