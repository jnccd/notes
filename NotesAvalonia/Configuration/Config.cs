using Avalonia.Logging;
using Notes.Interface;
using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace NotesAvalonia.Configuration
{
    public static class Config
    {
        static readonly object lockject = new object();
        public static readonly string PersonalPath = Notes.Interface.Logger.PersonalPath;
        static readonly string configPath = PersonalPath + "config.json";
        static readonly string configBackupPath = PersonalPath + "config_backup.json";
        public static bool UnsavedChanges = false;

        // Same shape as NoteJson.Default plus converters for Avalonia structs (PixelPoint/Color)
        // that STJ cannot assign member-by-member. Uses the source-generated resolver so the
        // config also loads/stores under NativeAOT (reflection-based STJ disabled).
        static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNameCaseInsensitive = true,
            TypeInfoResolver = ConfigJsonContext.Default,
            Converters = { new PixelPointJsonConverter(), new ColorJsonConverter() }
        };
        public static ConfigData Data
        {
            get
            {
                lock (lockject)
                {
                    UnsavedChanges = true;
                    return data;
                }
            }
            set
            {
                UnsavedChanges = true;
                data = value;
            }
        }
        private static ConfigData data = new ConfigData();

        static Config()
        {
            if (Config.Exists())
                Config.Load();
            else
                Config.Data = new ConfigData();
        }

        public static string GetConfigPath()
        {
            return configPath;
        }
        public static bool Exists()
        {
            return File.Exists(configPath);
        }
        public static void Save()
        {
            lock (lockject)
            {
                // Android kills background apps at any moment, and a direct write that is interrupted
                // leaves a half-written config - the session tokens and every unsynced note would be
                // lost. Write a temp file next to the config and swap it in, keeping the previous
                // intact config as the backup.
                string tempPath = configPath + ".tmp";
                try
                {
                    File.WriteAllText(tempPath, JsonSerializer.Serialize(Data, JsonOptions));
                    if (File.Exists(configPath))
                        File.Copy(configPath, configBackupPath, true);
                    File.Move(tempPath, configPath, true);

                    UnsavedChanges = false;
                }
                catch (Exception e)
                {
                    Notes.Interface.Logger.WriteLine($"[Config] Could not save {configPath}: {e}", Notes.Interface.LogLevel.Error);
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                    throw;
                }
            }
        }
        public static void Load()
        {
            lock (lockject)
            {
                ConfigData? loaded = TryRead(configPath);
                if (loaded == null && File.Exists(configBackupPath))
                {
                    loaded = TryRead(configBackupPath);
                    if (loaded != null)
                    {
                        Notes.Interface.Logger.WriteLine("[Config] config.json was unreadable; recovered the previous config from the backup", Notes.Interface.LogLevel.Warn);
                        // Remove the unreadable main so the next Save does not copy it over the good
                        // backup. Until then the backup is what keeps the tokens and notes alive.
                        try { File.Delete(configPath); } catch { }
                    }
                }

                Data = loaded ?? new ConfigData();

                // Collapse redundant queued updates (per-keystroke duplicates etc.) that may have
                // accumulated while changes could not be delivered. The pruned file is written on
                // the next Save().
                Data.CompactUnsyncedChanges();
            }

            static ConfigData? TryRead(string path)
            {
                if (!File.Exists(path))
                    return null;
                try
                {
                    return JsonSerializer.Deserialize<ConfigData>(File.ReadAllText(path), JsonOptions);
                }
                catch (Exception e)
                {
                    Notes.Interface.Logger.WriteLine($"[Config] Could not read {path}: {e}", Notes.Interface.LogLevel.Error);
                    return null;
                }
            }
        }
        public static void LoadFrom(string JSON)
        {
            lock (lockject)
            {
                Data = JsonSerializer.Deserialize<ConfigData>(JSON, JsonOptions) ?? Data;
            }
        }
        public static new string ToString()
        {
            string output = "";

            // ConfigData members are public properties now (a few remaining fields carry
            // [JsonInclude]); list both so the debug output stays useful.
            var members = typeof(ConfigData)
                .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                .Cast<System.Reflection.MemberInfo>()
                .Concat(typeof(ConfigData)
                    .GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)
                    .Where(f => f.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIncludeAttribute), false).Length > 0));
            foreach (var member in members)
            {
                object? value = member switch
                {
                    System.Reflection.PropertyInfo p => p.GetValue(Data),
                    System.Reflection.FieldInfo f => f.GetValue(Data),
                    _ => null
                };
                output += "\n" + member.Name + ": ";

                var valueType = (member as System.Reflection.PropertyInfo)?.PropertyType ?? (member as System.Reflection.FieldInfo)?.FieldType;
                if (valueType != typeof(string) && value is IEnumerable a)
                {
                    output += "\n";
                    foreach (var item in a)
                        output += item + ", ";
                }
                else
                {
                    output += value + "\n";
                }
            }

            return output;
        }
    }
}
