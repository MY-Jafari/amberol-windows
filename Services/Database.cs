using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AmberolWpf.Models;

namespace AmberolWpf.Services
{
    public class Database
    {
        private readonly string _appDir;
        private readonly string _tracksPath;
        private readonly string _playlistsPath;
        private readonly string _settingsPath;
        private readonly string _historyPath;
        private readonly string _trackIdsPath;
        private readonly object _lock = new object();

        private static Database _instance;
        public static Database Instance => _instance ??= new Database();

        public string CoversDir { get; }

        private Database()
        {
            _appDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AmberolNet");
            if (!Directory.Exists(_appDir))
            {
                Directory.CreateDirectory(_appDir);
            }

            CoversDir = Path.Combine(_appDir, "covers");
            if (!Directory.Exists(CoversDir))
            {
                Directory.CreateDirectory(CoversDir);
            }

            _tracksPath = Path.Combine(_appDir, "tracks.json");
            _playlistsPath = Path.Combine(_appDir, "playlists.json");
            _settingsPath = Path.Combine(_appDir, "settings.json");
            _historyPath = Path.Combine(_appDir, "history.json");
            _trackIdsPath = Path.Combine(_appDir, "track_ids.json");

            InitializeDefaultPlaylists();
        }

        private static readonly JsonSerializerOptions IndentedJson = new() { WriteIndented = true };

        private static void WriteJsonAtomic<T>(string path, T value)
        {
            string json = JsonSerializer.Serialize(value, IndentedJson);
            string tempPath = path + ".tmp";
            string backupPath = path + ".bak";
            File.WriteAllText(tempPath, json);
            try
            {
                if (File.Exists(path))
                {
                    // Atomic replace keeps the previous file as a .bak fallback.
                    File.Replace(tempPath, path, backupPath, ignoreMetadataErrors: true);
                }
                else
                {
                    File.Move(tempPath, path);
                }
            }
            catch
            {
                try { File.Move(tempPath, path, overwrite: true); } catch { try { File.Delete(tempPath); } catch { } throw; }
            }
        }

        private static T? ReadJson<T>(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<T>(File.ReadAllText(path));
                    if (parsed != null) return parsed;
                }
                catch { }
            }

            // Fall back to the previous file if the main file is missing,
            // corrupted, or invalid (for example after an interrupted write).
            string backupPath = path + ".bak";
            if (File.Exists(backupPath))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<T>(File.ReadAllText(backupPath));
                    if (parsed != null) return parsed;
                }
                catch { }
            }
            return default;
        }

        public Dictionary<string, int> GetTrackIdMap()
        {
            lock (_lock)
            {
                var raw = ReadJson<Dictionary<string, int>>(_trackIdsPath);
                var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                if (raw != null)
                {
                    foreach (var pair in raw)
                    {
                        if (!string.IsNullOrWhiteSpace(pair.Key) && pair.Value > 0)
                        {
                            map[pair.Key] = pair.Value;
                        }
                    }
                }
                return map;
            }
        }

        public void SaveTrackIdMap(Dictionary<string, int> map)
        {
            lock (_lock)
            {
                try
                {
                    WriteJsonAtomic(_trackIdsPath, map);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving track id map: " + ex.Message);
                }
            }
        }

        private void InitializeDefaultPlaylists()
        {
            lock (_lock)
            {
                if (!File.Exists(_playlistsPath) && !File.Exists(_playlistsPath + ".bak"))
                {
                    var defaultPlaylists = new List<Playlist>
                    {
                        new Playlist
                        {
                            Id = 1,
                            Name = "Library",
                            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                            TrackIds = new List<int>()
                        }
                    };
                    SavePlaylists(defaultPlaylists);
                }
            }
        }

        public List<Track> GetTracks()
        {
            lock (_lock)
            {
                return ReadJson<List<Track>>(_tracksPath) ?? new List<Track>();
            }
        }

        public void SaveTracks(List<Track> tracks)
        {
            lock (_lock)
            {
                try
                {
                    WriteJsonAtomic(_tracksPath, tracks);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving tracks: " + ex.Message);
                }
            }
        }

        public List<Playlist> GetPlaylists()
        {
            lock (_lock)
            {
                var playlists = ReadJson<List<Playlist>>(_playlistsPath) ?? new List<Playlist>();
                foreach (var playlist in playlists)
                {
                    playlist.TrackIds ??= new List<int>();
                }
                return playlists;
            }
        }

        public void SavePlaylists(List<Playlist> playlists)
        {
            lock (_lock)
            {
                try
                {
                    WriteJsonAtomic(_playlistsPath, playlists);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving playlists: " + ex.Message);
                }
            }
        }

        public void ToggleTrackInPlaylist(string playlistName, int trackId)
        {
            lock (_lock)
            {
                var playlists = GetPlaylists();
                var p = playlists.Find(x => x.Name == playlistName);
                if (p == null)
                {
                    p = new Playlist
                    {
                        Id = playlistName == "Favorites" ? 2 : playlists.Count + 1,
                        Name = playlistName,
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                        TrackIds = new List<int>()
                    };
                    playlists.Add(p);
                }

                if (p.TrackIds.Contains(trackId))
                {
                    p.TrackIds.Remove(trackId);
                }
                else
                {
                    p.TrackIds.Add(trackId);
                }
                p.UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                SavePlaylists(playlists);
            }
        }

        public bool IsTrackInPlaylist(string playlistName, int trackId)
        {
            lock (_lock)
            {
                var playlists = GetPlaylists();
                var p = playlists.Find(x => x.Name == playlistName);
                if (p == null) return false;
                return p.TrackIds.Contains(trackId);
            }
        }

        public List<Setting> GetSettings()
        {
            lock (_lock)
            {
                return ReadJson<List<Setting>>(_settingsPath) ?? new List<Setting>();
            }
        }

        public string GetSetting(string key, string defaultValue = "")
        {
            lock (_lock)
            {
                var settings = GetSettings();
                var match = settings.FirstOrDefault(s => s.Key == key);
                return match != null ? match.Value : defaultValue;
            }
        }

        public void SetSetting(string key, string value)
        {
            lock (_lock)
            {
                var settings = GetSettings();
                var match = settings.FirstOrDefault(s => s.Key == key);
                long current = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (match != null)
                {
                    match.Value = value;
                    match.UpdatedAt = current;
                }
                else
                {
                    settings.Add(new Setting
                    {
                        Key = key,
                        Value = value,
                        UpdatedAt = current
                    });
                }

                try
                {
                    WriteJsonAtomic(_settingsPath, settings);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving settings: " + ex.Message);
                }
            }
        }

        public List<HistoryItem> GetHistory()
        {
            lock (_lock)
            {
                return ReadJson<List<HistoryItem>>(_historyPath) ?? new List<HistoryItem>();
            }
        }

        public void AddHistoryItem(int trackId, double position)
        {
            lock (_lock)
            {
                var history = GetHistory();
                history.Add(new HistoryItem
                {
                    TrackId = trackId,
                    PlayedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                    Position = position
                });

                try
                {
                    WriteJsonAtomic(_historyPath, history);
                }
                catch (Exception ex)
                {
                    Console.WriteLine("Error saving history: " + ex.Message);
                }
            }
        }
    }
}
