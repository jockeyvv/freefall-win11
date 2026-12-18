using System;
using System.Diagnostics;

namespace Freefall.Desktop
{
    // Both the vision test and the desktop task use the very same explicit
    // model, endpoint and credential. No machine-wide environment is changed.
    internal static class ModelConnection
    {
        internal static void Apply(ProcessStartInfo start, string spec, string keyName, string key, string endpoint)
        {
            var env = start.EnvironmentVariables;
            foreach (var name in new[] { "FREEFALL_DESKTOP_KEY_VENDOR", "FREEFALL_DESKTOP_API_KEY" }) env.Remove(name);
            if (string.IsNullOrEmpty(spec)) return;
            var vendor = spec.Split(new[] { ':' }, 2)[0];
            env["FREEFALL_PROVIDER"] = spec;
            if (!string.IsNullOrEmpty(keyName))
            {
                env[keyName] = key ?? string.Empty;
                env["FREEFALL_DESKTOP_KEY_VENDOR"] = vendor;
                env["FREEFALL_DESKTOP_API_KEY"] = key ?? string.Empty;
            }
            if (string.IsNullOrEmpty(endpoint)) return;
            env["FREEFALL_" + vendor.ToUpperInvariant().Replace('-', '_') + "_BASE_URL"] = endpoint;
        }
    }
}
