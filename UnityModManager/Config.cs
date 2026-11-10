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
            public int CheckUpdates = 1;
            /// <summary>Updates the installer finds when checking are queued at once; the next start installs them.</summary>
            public bool AutoUpdate = true;
            public int ShowOnStart = 1;
            public float WindowWidth;
            public float WindowHeight;
            public float UIScale = 1f;
            /// <summary>An OS font name; null uses the bundled Pretendard. Stored as Font so stock UMM's automatic UIFont choice is not carried over.</summary>
            [XmlElement("Font")]
            public string UIFont = null;
            /// <summary>The window's language code (en, ko); null follows the system language.</summary>
            public string Language = null;
            public DateTime LastUpdateCheck;

            public List<Mod> ModParams = new List<Mod>();

            static readonly string filepath = Path.Combine(Path.GetDirectoryName(typeof(Param).Assembly.Location), "Params.xml");

            public void Save()
            {
                try
                {
                    ModParams.Clear();
                    foreach (var mod in modEntries)
                    {
                        ModParams.Add(new Mod { Id = mod.Info.Id, Enabled = mod.Enabled, Hotkey = mod.Hotkey });
                    }
                    using (var writer = new StreamWriter(filepath))
                    {
                        var serializer = new XmlSerializer(typeof(Param));
                        serializer.Serialize(writer, this);
                    }
                }
                catch (Exception e)
                {
                    Logger.Error($"Can't write file '{filepath}'.");
                    Debug.LogException(e);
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
                            
                            return result;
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

                            return result;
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

        [XmlRoot("Config")]
        public class GameInfo
        {
            [XmlAttribute]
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
            /// <summary>
            /// Folder with MelonLoader's Mods, Plugins, UserLibs and UserData, relative to the game folder. Default: the game folder.
            /// </summary>
            public string MelonBaseDirectory;
            /// <summary>
            /// BepInEx folder (with plugins and config), relative to the game folder. Default: BepInEx.
            /// </summary>
            public string BepInExDirectory;

            static readonly string filepath = Path.Combine(Path.GetDirectoryName(typeof(GameInfo).Assembly.Location), "Config.xml");

            /// <summary>
            /// Config.xml is optional; without it the starting point is detected automatically.
            /// </summary>
            public static GameInfo Load()
            {
                var obj = new GameInfo { ModsDirectory = "Mods", ModInfo = "Info.json" };
                if (!File.Exists(filepath))
                    return obj;

                try
                {
                    // XmlReader instead of XmlSerializer: the serializer's first use costs ~200 ms at startup.
                    using (var reader = XmlReader.Create(filepath))
                    {
                        reader.MoveToContent();
                        obj.Name = reader.GetAttribute(nameof(Name));
                        reader.Read();
                        while (!reader.EOF)
                        {
                            if (reader.NodeType == XmlNodeType.Element && typeof(GameInfo).GetField(reader.Name) is FieldInfo field)
                                field.SetValue(obj, reader.ReadElementContentAsString());
                            else
                                reader.Read();
                        }
                    }

                    if (!string.IsNullOrEmpty(obj.Name))
                    {
                        obj.Name = obj.Name.Replace("&amp;", "&");
                    }
                    if (!string.IsNullOrEmpty(obj.Folder))
                    {
                        obj.Folder = obj.Folder.Replace("&amp;", "&");
                    }
                    if (!string.IsNullOrEmpty(obj.GameExe))
                    {
                        obj.GameExe = obj.GameExe.Replace("&amp;", "&");
                    }

                    return obj;
                }
                catch (Exception e)
                {
                    Logger.Error($"Can't read file '{filepath}'.");
                    Logger.LogException(e);
                    return null;
                }
            }
        }
    }
}