using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace AmberolWpf.Services
{
    /// <summary>
    /// Persists the list of music folders that make up the library and enumerates
    /// supported audio files across all of them.
    /// </summary>
    public static class LibraryService
    {
        private const string FoldersSetting = "library_folders";
        private const string LegacyFolderSetting = "last_scanned_folder";

        public static List<string> GetFolders()
        {
            var db = Database.Instance;
            string? json = null;
            var raw = db.GetSetting(FoldersSetting, "");
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    json = raw;
                    var parsed = JsonSerializer.Deserialize<List<string>>(raw);
                    if (parsed != null)
                    {
                        return NormalizeFolders(parsed);
                    }
                }
                catch
                {
                    // Fall through to legacy single-folder setting.
                }
            }

            // Migrate the old single-folder setting on first run of this version.
            string legacy = db.GetSetting(LegacyFolderSetting, "");
            if (!string.IsNullOrWhiteSpace(legacy))
            {
                var migrated = NormalizeFolders(new[] { legacy }, requireExisting: true);
                if (migrated.Count > 0)
                {
                    SaveFolders(migrated);
                    return migrated;
                }
            }

            return new List<string>();
        }

        public static void SaveFolders(IEnumerable<string> folders)
        {
            var normalized = NormalizeFolders(folders);
            var db = Database.Instance;
            db.SetSetting(FoldersSetting, JsonSerializer.Serialize(normalized));
            // Keep the legacy key populated for compatibility with older builds.
            db.SetSetting(LegacyFolderSetting, normalized.Count > 0 ? normalized[0] : "");
        }

        public static List<string> AddFolders(IEnumerable<string> folders)
        {
            var current = GetFolders();
            var comparer = StringComparer.OrdinalIgnoreCase;
            var existing = new HashSet<string>(current, comparer);
            var added = new List<string>();

            foreach (var folder in NormalizeFolders(folders))
            {
                if (existing.Add(folder))
                {
                    current.Add(folder);
                    added.Add(folder);
                }
            }

            if (added.Count > 0)
            {
                SaveFolders(current);
            }
            return added;
        }

        public static bool RemoveFolder(string folder)
        {
            var current = GetFolders();
            string normalized = NormalizeFolder(folder) ?? folder;
            bool removed = current.RemoveAll(f => f.Equals(normalized, StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
            {
                SaveFolders(current);
            }
            return removed;
        }

        public static bool IsPathInsideFolder(string filePath, string folder)
        {
            try
            {
                string fullFile = Path.GetFullPath(filePath);
                string fullFolder = Path.GetFullPath(folder)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                return fullFile.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static List<string> EnumerateAudioFiles(IEnumerable<string> folders, List<string>? failedFolders = null)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var result = new List<string>();

            foreach (var folder in folders)
            {
                if (string.IsNullOrWhiteSpace(folder)) continue;
                if (!Directory.Exists(folder))
                {
                    failedFolders?.Add(folder);
                    continue;
                }

                try
                {
                    foreach (var file in Directory.EnumerateFiles(folder, "*.*", SearchOption.AllDirectories))
                    {
                        if (AudioTagReader.IsSupportedExtension(file) && seen.Add(Path.GetFullPath(file)))
                        {
                            result.Add(file);
                        }
                    }
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"Failed to enumerate folder '{folder}': {ex.Message}");
                    failedFolders?.Add(folder);
                }
            }

            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        public static string? NormalizeFolder(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try
            {
                string trimmed = folder.Trim().Trim('"');
                if (!Directory.Exists(trimmed)) return null;
                return Path.GetFullPath(trimmed)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return null;
            }
        }

        private static List<string> NormalizeFolders(IEnumerable<string> folders, bool requireExisting = false)
        {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var seen = new HashSet<string>(comparer);
            var list = new List<string>();
            foreach (var folder in folders)
            {
                string? normalized = requireExisting ? NormalizeFolder(folder) : NormalizeFolderPreservingMissing(folder);
                if (normalized != null && seen.Add(normalized))
                {
                    list.Add(normalized);
                }
            }
            return list;
        }

        private static string? NormalizeFolderPreservingMissing(string? folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return null;
            try
            {
                string trimmed = folder.Trim().Trim('"');
                string full = Path.GetFullPath(trimmed);
                if (full.Length > 3)
                {
                    full = full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                }
                return full;
            }
            catch
            {
                return null;
            }
        }
    }
}
