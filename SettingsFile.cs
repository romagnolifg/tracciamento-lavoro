using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Tracciamento_lavoro
{
    /// <summary>
    /// settings.txt as a simple key=value store. Unknown or missing keys
    /// behave as null, and saving rewrites every known key that has a value.
    /// All callers are on the UI thread; the file is tiny.
    /// </summary>
    internal static class SettingsFile
    {
        internal static Dictionary<string, string> Load(string path)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (!File.Exists(path)) return map;
                foreach (string line in File.ReadAllLines(path))
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string value = line.Substring(eq + 1).Trim();
                    if (key.Length > 0 && value.Length > 0) map[key] = value;
                }
            }
            catch (Exception) { /* behave as "no saved settings" */ }
            return map;
        }

        internal static string? Get(string path, string key)
            => Load(path).GetValueOrDefault(key);

        /// <summary>Set (or remove when value is null/empty) one key, keeping the others.</summary>
        internal static void Set(string path, string key, string? value)
        {
            var map = Load(path);
            if (string.IsNullOrEmpty(value)) map.Remove(key);
            else map[key] = value;
            Save(path, map);
        }

        internal static void Save(string path, Dictionary<string, string> map)
        {
            try
            {
                var sb = new StringBuilder();
                foreach (var pair in map.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
                    sb.Append(pair.Key).Append('=').Append(pair.Value).Append('\n');
                File.WriteAllText(path, sb.ToString());
            }
            catch (Exception) { /* losing saved settings is not fatal */ }
        }
    }
}
