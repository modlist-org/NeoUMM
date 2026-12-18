using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Serialization;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public class ModSettings
        {
            /// <summary>
            /// By default, it will save the data to the Mods/%Name%/Settings.xml [0.31.1]
            /// </summary>
            /// <remarks>
            /// Before version [0.31.1] it was necessary to override
            /// </remarks>
            public virtual void Save(ModEntry modEntry)
            {
                Save(this, modEntry);
            }

            public virtual string GetPath(ModEntry modEntry)
            {
                return Path.Combine(modEntry.Path, "Settings.xml");
            }

            public static void Save<T>(T data, ModEntry modEntry) where T : ModSettings, new()
            {
                Save<T>(data, modEntry, null);
            }

            /// <summary>
            /// [0.20.0]
            /// </summary>
            public static void Save<T>(T data, ModEntry modEntry, XmlAttributeOverrides attributes) where T : ModSettings, new()
            {
                var filepath = data.GetPath(modEntry);
                try
                {
                    if (!modEntry.OwnsSettings)
                        return;
                    var serializer = attributes == null ? new XmlSerializer(data.GetType()) : new XmlSerializer(data.GetType(), attributes);
                    Utils.WriteAtomic(filepath, stream =>
                    {
                        using (var writer = new StreamWriter(stream))
                        {
                            serializer.Serialize(writer, data);
                        }
                    });
                    // A later write in the same callback must not hide an earlier failure.
                    if (!modEntry.SavingSettings)
                        modEntry.SaveFailed = false;
                }
                catch (Exception e)
                {
                    modEntry.SaveFailed = true;
                    modEntry.Logger.Error($"Can't save {filepath}.");
                    modEntry.Logger.LogException(e);
                }
            }

            public static T Load<T>(ModEntry modEntry) where T : ModSettings, new()
            {
                return Load<T>(modEntry, null);
            }

            public static T Load<T>(ModEntry modEntry, XmlAttributeOverrides attributes) where T : ModSettings, new()
            {
                var t = new T();
                var filepath = t.GetPath(modEntry);
                if (File.Exists(filepath))
                {
                    try
                    {
                        using (var stream = File.OpenRead(filepath))
                        {
                            var serializer = attributes == null ? new XmlSerializer(typeof(T)) : new XmlSerializer(typeof(T), attributes);
                            var result = (T)serializer.Deserialize(stream);
                            return result ?? t;
                        }
                    }
                    catch (Exception e)
                    {
                        modEntry.Logger.Error($"Can't read {filepath}.");
                        modEntry.Logger.LogException(e);
                    }
                }

                return t;
            }
        }
    }
}
