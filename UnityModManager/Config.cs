using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Xml;
using System.Xml.Serialization;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public sealed class Param
        {
            [Serializable]
            public class Mod
            {
                [XmlAttribute]
                public string Id;
                [XmlAttribute]
                public bool Enabled = true;
                public KeyBinding Hotkey = new KeyBinding();
            }

            public static KeyBinding DefaultHotkey = new KeyBinding { keyCode = KeyCode.F10, modifiers = 1 };
            public static KeyBinding EscapeHotkey = new KeyBinding { keyCode = KeyCode.Escape };
            public KeyBinding Hotkey = new KeyBinding();
            public List<KeyBinding> AdditionalHotkeys = new List<KeyBinding>();

            internal void NormalizeHotkeys()
            {
                AdditionalHotkeys.RemoveAll(key => key == null || key.keyCode == KeyCode.None);
                if (Hotkey.keyCode == KeyCode.None && AdditionalHotkeys.Count > 0)
                {
                    Hotkey = AdditionalHotkeys[0];
                    AdditionalHotkeys.RemoveAt(0);
                }
            }

            internal bool WindowHotkeyUp()
            {
                if (Hotkey.keyCode == KeyCode.None) return DefaultHotkey.Up();
                return Hotkey.Up() || AdditionalHotkeys.Exists(key => key.Up());
            }

            public int CheckUpdates = 1;
            /// <summary>Updates the installer finds when checking are queued at once; the next start installs them.</summary>
            public bool AutoUpdate = false;
            public int ShowOnStart = 1;
            /// <summary>Watches the Mods folder: new mods load, changed dlls reload, removed folders unload.</summary>
            public bool HotReload = false;
            public float WindowWidth;
            public float WindowHeight;
            public float UIScale = 1f;
            /// <summary>An OS font name; null uses the bundled Pretendard. Stored as Font so stock UMM's automatic UIFont choice is not carried over.</summary>
            [XmlElement("Font")]
            public string UIFont = null;
            /// <summary>The window's language code (en, ko); null follows the system language.</summary>
            public string Language = null;
            public DateTime LastUpdateCheck;
            public DateTime LastInstallerUpdateCheck;

            public List<Mod> ModParams = new List<Mod>();

            static string filepath => Path.Combine(ManagerDir, "Params.xml");

            internal void Remember(ModEntry mod)
            {
                var p = ModParams.Find(x => x.Id == mod.Info.Id);
                if (p == null)
                    ModParams.Add(p = new Mod { Id = mod.Info.Id });
                p.Enabled = mod.Enabled;
                p.Hotkey = mod.Hotkey;
            }

            public void Save()
            {
                try
                {
                    // Updated in place so mods missing this run keep their saved entry.
                    foreach (var mod in modEntries)
                        Remember(mod);
                    var serializer = new XmlSerializer(typeof(Param));
                    Utils.WriteAtomic(filepath, stream =>
                    {
                        using (var writer = new StreamWriter(stream))
                        {
                            serializer.Serialize(writer, this);
                        }
                    });
                }
                catch (Exception e)
                {
                    Logger.Error($"Can't write file '{filepath}'.");
#if IL2CPP
                    Logger.LogException(e);
#else
                    Debug.LogException(e);
#endif
                }
            }

            public static Param Load()
            {
                if (File.Exists(filepath))
                {
                    try
                    {
                        using (var stream = File.OpenRead(filepath))
                        {
                            var serializer = new XmlSerializer(typeof(Param));
                            var result = serializer.Deserialize(stream) as Param;
                            result?.NormalizeHotkeys();

                            return result ?? new Param();
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Can't read file '{filepath}'.");
                        Logger.LogException(e);
                    }
                }
                return new Param();
            }

            internal void ReadModParams()
            {
                foreach (var item in ModParams)
                {
                    var mod = FindMod(item.Id);
                    if (mod != null)
                    {
                        mod.Enabled = item.Enabled;
                        mod.Hotkey = item.Hotkey != null ? item.Hotkey : new KeyBinding();
                    }
                }
            }
        }

        [XmlRoot("Param")]
        public sealed class InstallerParam
        {
            public string APIkey;

            public static InstallerParam Load()
            {
                var filepath = Path.Combine(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "UnityModManagerNet"), "Params.xml");
                if (File.Exists(filepath))
                {
                    try
                    {
                        using (var stream = File.OpenRead(filepath))
                        {
                            var serializer = new XmlSerializer(typeof(InstallerParam));
                            var result = serializer.Deserialize(stream) as InstallerParam;

                            return result ?? new InstallerParam();
                        }
                    }
                    catch (Exception e)
                    {
                        Logger.Error($"Can't read file '{filepath}'.");
                        Logger.LogException(e);
                    }
                }
                return new InstallerParam();
            }
        }

        /// <summary>
        /// UMM's game settings, kept for mods that read them. NeoUMM has no config file: it finds the starting point itself.
        /// </summary>
        public class GameInfo
        {
            public string Name;
            public string Folder;
            public string ModsDirectory;
            public string ModInfo;
            public string EntryPoint;
            public string StartingPoint;
            public string UIStartingPoint;
            public string TextureReplacingPoint;
            public string SessionStartPoint;
            public string SessionStopPoint;
            public string GameExe;
            public string GameVersionPoint;
            public string MinimalManagerVersion;

            public static GameInfo Load() => new GameInfo { ModsDirectory = "Mods", ModInfo = "Info.json" };
        }
    }
}
