using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace HkmpItemSync.Sync
{
    internal static class VanillaData
    {
        private const string ResourceName = "HkmpItemSync.Resources.vanilla.json";

        private sealed class Entry
        {
            public string location { get; set; }
            public string item { get; set; }
        }

        public static List<(string location, string item)> Load()
        {
            var assembly = Assembly.GetExecutingAssembly();
            using (var stream = assembly.GetManifestResourceStream(ResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("The embedded vanilla item catalog is missing: " + ResourceName);

                using (var reader = new StreamReader(stream))
                {
                    var entries = JsonConvert.DeserializeObject<List<Entry>>(reader.ReadToEnd());
                    if (entries == null || entries.Count == 0)
                        throw new InvalidDataException("The embedded vanilla item catalog is empty or invalid.");

                    var result = new List<(string location, string item)>(entries.Count);
                    var seen = new Dictionary<string, int>(StringComparer.Ordinal);
                    foreach (var entry in entries)
                    {
                        if (entry == null || string.IsNullOrWhiteSpace(entry.location) || string.IsNullOrWhiteSpace(entry.item))
                            continue;

                        var location = entry.location.Trim();
                        var item = entry.item.Trim();
                        var key = location + "\0" + item;
                        var maximumOccurrences =
                            key == "Sly\0Mask_Shard" || key == "Sly_(Key)\0Mask_Shard" ? 2 :
                            key == "Salubra\0Charm_Notch" ? 4 : 1;
                        int occurrenceCount;
                        seen.TryGetValue(key, out occurrenceCount);
                        if (occurrenceCount >= maximumOccurrences) continue;
                        seen[key] = occurrenceCount + 1;
                        result.Add((location, item));
                    }

                    if (result.Count == 0)
                        throw new InvalidDataException("The embedded vanilla item catalog contains no usable location/item mappings.");

                    return result;
                }
            }
        }
    }
}
