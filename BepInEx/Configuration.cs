using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
#if !BEPINEX_CORE
using System.Runtime.CompilerServices;
#endif
using System.Text;
using System.Text.RegularExpressions;
using BepInEx.Logging;
#if !BEPINEX_CORE
using UnityEngine;
#endif
using Logger = BepInEx.Logging.Logger;

namespace BepInEx.Configuration
{
    /// <summary>A BepInEx .cfg file. Reads and writes the same format as BepInEx 5/6, keeping values no plugin has bound.</summary>
    public class ConfigFile : IDictionary<ConfigDefinition, ConfigEntryBase>
    {
        readonly BepInPlugin _ownerMetadata;
        readonly object _ioLock = new object();
        bool _suppressSave;

        protected Dictionary<ConfigDefinition, ConfigEntryBase> Entries { get; } = new Dictionary<ConfigDefinition, ConfigEntryBase>();
        Dictionary<ConfigDefinition, string> OrphanedEntries { get; } = new Dictionary<ConfigDefinition, string>();

        public string ConfigFilePath { get; }
        public bool SaveOnConfigSet { get; set; } = true;

        public event EventHandler ConfigReloaded;
        public event EventHandler<SettingChangedEventArgs> SettingChanged;

        public ConfigFile(string configPath, bool saveOnInit) : this(configPath, saveOnInit, null) { }

        public ConfigFile(string configPath, bool saveOnInit, BepInPlugin ownerMetadata)
        {
            _ownerMetadata = ownerMetadata;
            if (configPath == null)
                throw new ArgumentNullException(nameof(configPath));
            ConfigFilePath = Path.GetFullPath(configPath);
            if (File.Exists(ConfigFilePath))
                Reload();
            else if (saveOnInit)
                Save();
        }

        [Obsolete("Use Keys instead")]
        public ReadOnlyCollection<ConfigDefinition> ConfigDefinitions
        {
            get
            {
                lock (_ioLock)
                    return Entries.Keys.ToList().AsReadOnly();
            }
        }

        [Obsolete("Use ((IDictionary<ConfigDefinition, ConfigEntryBase>)configFile).Values instead")]
        public ConfigEntryBase[] GetConfigEntries()
        {
            lock (_ioLock)
                return Entries.Values.ToArray();
        }

        public int Count
        {
            get
            {
                lock (_ioLock)
                    return Entries.Count;
            }
        }

        public bool IsReadOnly => false;

        public ConfigEntryBase this[ConfigDefinition key]
        {
            get
            {
                lock (_ioLock)
                    return Entries[key];
            }
        }

        public ConfigEntryBase this[string section, string key] => this[new ConfigDefinition(section, key)];

        ConfigEntryBase IDictionary<ConfigDefinition, ConfigEntryBase>.this[ConfigDefinition key]
        {
            get => this[key];
            set => throw new InvalidOperationException("Directly setting a config entry is not supported");
        }

        public ICollection<ConfigDefinition> Keys
        {
            get
            {
                lock (_ioLock)
                    return Entries.Keys.ToArray();
            }
        }

        ICollection<ConfigEntryBase> IDictionary<ConfigDefinition, ConfigEntryBase>.Values
        {
            get
            {
                lock (_ioLock)
                    return Entries.Values.ToArray();
            }
        }

        public void Reload()
        {
            lock (_ioLock)
            {
                var prevSaveOnConfigSet = SaveOnConfigSet;
                SaveOnConfigSet = false;
                try
                {
                    OrphanedEntries.Clear();
                    var section = string.Empty;
                    foreach (var rawLine in File.ReadAllLines(ConfigFilePath))
                    {
                        var line = rawLine.Trim();
                        if (line.StartsWith("#"))
                            continue;
                        if (line.StartsWith("[") && line.EndsWith("]"))
                        {
                            section = line.Substring(1, line.Length - 2).Trim();
                            continue;
                        }
                        var parts = line.Split(new[] { '=' }, 2);
                        if (parts.Length != 2)
                            continue;
                        ConfigDefinition definition;
                        try
                        {
                            definition = new ConfigDefinition(section, parts[0].Trim());
                        }
                        catch (ArgumentException ex)
                        {
                            Logging.Logger.LogWarning($"Skipping invalid config line in {ConfigFilePath}: {ex.Message}");
                            continue;
                        }
                        var value = parts[1].Trim();
                        Entries.TryGetValue(definition, out var entry);
                        if (entry != null)
                            entry.SetSerializedValue(value);
                        else
                            OrphanedEntries[definition] = value;
                    }
                }
                finally
                {
                    SaveOnConfigSet = prevSaveOnConfigSet;
                }
            }
            Raise(ConfigReloaded, h => h(this, EventArgs.Empty));
        }

        struct SaveItem
        {
            public ConfigDefinition Key;
            public ConfigEntryBase Entry;
            public string Value;
        }

        public void Save()
        {
            lock (_ioLock)
            {
                var directory = Path.GetDirectoryName(ConfigFilePath);
                if (directory != null)
                    Directory.CreateDirectory(directory);
                var sections = new SortedDictionary<string, List<SaveItem>>(Comparer<string>.Default);
                foreach (var kv in Entries)
                {
                    if (!sections.TryGetValue(kv.Key.Section, out var list))
                        sections[kv.Key.Section] = list = new List<SaveItem>();
                    list.Add(new SaveItem { Key = kv.Key, Entry = kv.Value, Value = kv.Value.GetSerializedValue() });
                }
                foreach (var kv in OrphanedEntries)
                {
                    if (!sections.TryGetValue(kv.Key.Section, out var list))
                        sections[kv.Key.Section] = list = new List<SaveItem>();
                    list.Add(new SaveItem { Key = kv.Key, Entry = null, Value = kv.Value });
                }
                // Written to a temp file first so a throwing converter or a crash cannot truncate the real config.
                var tmp = ConfigFilePath + ".tmp";
                try
                {
                    using var writer = new StreamWriter(tmp, false, Utility.UTF8NoBom);
                    if (_ownerMetadata != null)
                    {
                        writer.WriteLine($"## Settings file was created by plugin {_ownerMetadata.Name} v{_ownerMetadata.Version}");
                        writer.WriteLine("## Plugin GUID: " + _ownerMetadata.GUID);
                        writer.WriteLine();
                    }
                    foreach (var section in sections)
                    {
                        writer.WriteLine("[" + section.Key + "]");
                        var items = section.Value;
                        for (var i = 0; i < items.Count; i++)
                        {
                            var item = items[i];
                            writer.WriteLine();
                            item.Entry?.WriteDescription(writer);
                            writer.WriteLine(item.Key.Key + " = " + item.Value);
                        }
                        writer.WriteLine();
                    }
                }
                catch
                {
                    try { File.Delete(tmp); } catch { }
                    throw;
                }
                Utility.ReplaceFile(tmp, ConfigFilePath);
            }
        }

#if !BEPINEX_CORE
        [Obsolete("Use ConfigFile[key] or TryGetEntry instead")]
        public ConfigEntry<T> GetSetting<T>(ConfigDefinition configDefinition) => TryGetEntry(configDefinition, out ConfigEntry<T> entry) ? entry : null;

        [Obsolete("Use ConfigFile[key] or TryGetEntry instead")]
        public ConfigEntry<T> GetSetting<T>(string section, string key) => TryGetEntry(section, key, out ConfigEntry<T> entry) ? entry : null;
#endif

        public bool TryGetEntry<T>(ConfigDefinition configDefinition, out ConfigEntry<T> entry)
        {
            lock (_ioLock)
            {
                if (Entries.TryGetValue(configDefinition, out var value))
                {
                    entry = (ConfigEntry<T>)value;
                    return true;
                }
                entry = null;
                return false;
            }
        }

        public bool TryGetEntry<T>(string section, string key, out ConfigEntry<T> entry) => TryGetEntry(new ConfigDefinition(section, key), out entry);

        public ConfigEntry<T> Bind<T>(ConfigDefinition configDefinition, T defaultValue, ConfigDescription configDescription = null)
        {
            if (!TomlTypeConverter.CanConvert(typeof(T)))
                throw new ArgumentException($"Type {typeof(T)} is not supported by the config system. Supported types: {string.Join(", ", TomlTypeConverter.GetSupportedTypes().Select(x => x.Name).ToArray())}");
            lock (_ioLock)
            {
                if (Entries.TryGetValue(configDefinition, out var existing))
                    return (ConfigEntry<T>)existing;
                var prevSuppress = _suppressSave;
                _suppressSave = true;
                ConfigEntry<T> entry;
                bool wasOrphan;
                string orphanValue = null;
                try
                {
                    entry = new ConfigEntry<T>(this, configDefinition, defaultValue, configDescription);
                    Entries[configDefinition] = entry;
                    wasOrphan = OrphanedEntries.TryGetValue(configDefinition, out orphanValue);
                    if (wasOrphan)
                    {
                        entry.SetSerializedValue(orphanValue);
                        OrphanedEntries.Remove(configDefinition);
                    }
                }
                finally
                {
                    _suppressSave = prevSuppress;
                }
                if (SaveOnConfigSet && !_suppressSave && (!wasOrphan || !string.Equals(entry.GetSerializedValue(), orphanValue, StringComparison.Ordinal)))
                    Save();
                return entry;
            }
        }

        public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, ConfigDescription configDescription = null)
            => Bind(new ConfigDefinition(section, key), defaultValue, configDescription);

        public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description)
            => Bind(new ConfigDefinition(section, key), defaultValue, new ConfigDescription(description, null));

#if !BEPINEX_CORE
        [Obsolete("Use Bind instead")]
        public ConfigEntry<T> AddSetting<T>(ConfigDefinition configDefinition, T defaultValue, ConfigDescription configDescription = null) => Bind(configDefinition, defaultValue, configDescription);

        [Obsolete("Use Bind instead")]
        public ConfigEntry<T> AddSetting<T>(string section, string key, T defaultValue, ConfigDescription configDescription = null) => Bind(section, key, defaultValue, configDescription);

        [Obsolete("Use Bind instead")]
        public ConfigEntry<T> AddSetting<T>(string section, string key, T defaultValue, string description) => Bind(section, key, defaultValue, description);

        [Obsolete("Use Bind instead")]
        public ConfigWrapper<T> Wrap<T>(string section, string key, string description = null, T defaultValue = default)
        {
            lock (_ioLock)
                return new ConfigWrapper<T>(Bind(new ConfigDefinition(section, key, description), defaultValue, string.IsNullOrEmpty(description) ? null : new ConfigDescription(description, null)));
        }

        [Obsolete("Use Bind instead")]
        public ConfigWrapper<T> Wrap<T>(ConfigDefinition configDefinition, T defaultValue = default) => Wrap(configDefinition.Section, configDefinition.Key, null, defaultValue);
#endif

        internal void OnSettingChanged(object sender, ConfigEntryBase changedEntryBase)
        {
            if (changedEntryBase == null)
                throw new ArgumentNullException(nameof(changedEntryBase));
            if (SaveOnConfigSet && !_suppressSave)
                Save();
            var args = new SettingChangedEventArgs(changedEntryBase);
            Raise(SettingChanged, h => h(sender, args));
        }

        // Each handler runs even if an earlier one throws.
        static void Raise<T>(T handlers, Action<T> invoke) where T : Delegate
        {
            if (handlers == null)
                return;
            foreach (T handler in handlers.GetInvocationList())
            {
                try
                {
                    invoke(handler);
                }
                catch (Exception ex)
                {
                    Logger.Log(LogLevel.Error, ex);
                }
            }
        }

        public IEnumerator<KeyValuePair<ConfigDefinition, ConfigEntryBase>> GetEnumerator() => Entries.GetEnumerator();
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

        void ICollection<KeyValuePair<ConfigDefinition, ConfigEntryBase>>.Add(KeyValuePair<ConfigDefinition, ConfigEntryBase> item)
        {
            lock (_ioLock)
                Entries.Add(item.Key, item.Value);
        }

        public bool Contains(KeyValuePair<ConfigDefinition, ConfigEntryBase> item)
        {
            lock (_ioLock)
                return ((ICollection<KeyValuePair<ConfigDefinition, ConfigEntryBase>>)Entries).Contains(item);
        }

        void ICollection<KeyValuePair<ConfigDefinition, ConfigEntryBase>>.CopyTo(KeyValuePair<ConfigDefinition, ConfigEntryBase>[] array, int arrayIndex)
        {
            lock (_ioLock)
                ((ICollection<KeyValuePair<ConfigDefinition, ConfigEntryBase>>)Entries).CopyTo(array, arrayIndex);
        }

        bool ICollection<KeyValuePair<ConfigDefinition, ConfigEntryBase>>.Remove(KeyValuePair<ConfigDefinition, ConfigEntryBase> item)
        {
            lock (_ioLock)
                return Entries.Remove(item.Key);
        }

        public bool ContainsKey(ConfigDefinition key)
        {
            lock (_ioLock)
                return Entries.ContainsKey(key);
        }

        public void Add(ConfigDefinition key, ConfigEntryBase value) => throw new InvalidOperationException("Directly adding a config entry is not supported");

        public bool Remove(ConfigDefinition key)
        {
            lock (_ioLock)
                return Entries.Remove(key);
        }

        public void Clear()
        {
            lock (_ioLock)
                Entries.Clear();
        }

        bool IDictionary<ConfigDefinition, ConfigEntryBase>.TryGetValue(ConfigDefinition key, out ConfigEntryBase value)
        {
            lock (_ioLock)
                return Entries.TryGetValue(key, out value);
        }
    }

    public abstract class ConfigEntryBase
    {
        public ConfigFile ConfigFile { get; }
        public ConfigDefinition Definition { get; }
        public ConfigDescription Description { get; }
        public Type SettingType { get; }
        public object DefaultValue { get; }
        public abstract object BoxedValue { get; set; }

        internal ConfigEntryBase(ConfigFile configFile, ConfigDefinition definition, Type settingType, object defaultValue, ConfigDescription configDescription)
        {
            ConfigFile = configFile ?? throw new ArgumentNullException(nameof(configFile));
            Definition = definition ?? throw new ArgumentNullException(nameof(definition));
            SettingType = settingType ?? throw new ArgumentNullException(nameof(settingType));
            Description = configDescription ?? ConfigDescription.Empty;
            if (Description.AcceptableValues != null && !SettingType.IsAssignableFrom(Description.AcceptableValues.ValueType))
                throw new ArgumentException("configDescription.AcceptableValues is for a different type than the type of this setting");
            DefaultValue = defaultValue;
            // As in BepInEx, this raises SettingChanged and saves when the default differs from default(T).
            BoxedValue = defaultValue;
        }

        public string GetSerializedValue() => TomlTypeConverter.ConvertToString(BoxedValue, SettingType);

        public void SetSerializedValue(string value)
        {
            try
            {
                BoxedValue = TomlTypeConverter.ConvertToValue(value, SettingType);
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Warning, $"Config value of setting \"{Definition}\" could not be parsed and will be ignored. Reason: {ex.Message}; Value: {value}");
            }
        }

        protected T ClampValue<T>(T value) => Description.AcceptableValues != null ? (T)Description.AcceptableValues.Clamp(value) : value;

        protected void OnSettingChanged(object sender) => ConfigFile.OnSettingChanged(sender, this);

        public void WriteDescription(StreamWriter writer)
        {
            if (!string.IsNullOrEmpty(Description.Description))
                writer.WriteLine("## " + Description.Description.Replace("\n", "\n## "));
            writer.WriteLine("# Setting type: " + SettingType.Name);
            writer.WriteLine("# Default value: " + TomlTypeConverter.ConvertToString(DefaultValue, SettingType));
            if (Description.AcceptableValues != null)
                writer.WriteLine(Description.AcceptableValues.ToDescriptionString());
            else if (SettingType.IsEnum)
            {
                writer.WriteLine("# Acceptable values: " + string.Join(", ", Enum.GetNames(SettingType)));
                if (SettingType.GetCustomAttributes(typeof(FlagsAttribute), true).Any())
                    writer.WriteLine("# Multiple values can be set at the same time by separating them with , (e.g. Debug, Warning)");
            }
        }
    }

    public sealed class ConfigEntry<T> : ConfigEntryBase
    {
        T _typedValue;

        public event EventHandler SettingChanged;

        internal ConfigEntry(ConfigFile configFile, ConfigDefinition definition, T defaultValue, ConfigDescription configDescription)
            : base(configFile, definition, typeof(T), defaultValue, configDescription)
        {
            configFile.SettingChanged += (sender, args) =>
            {
                if (args.ChangedSetting == this)
                    SettingChanged?.Invoke(sender, args);
            };
        }

        public T Value
        {
            get => _typedValue;
            set
            {
                value = ClampValue(value);
                if (Equals(_typedValue, value))
                    return;
                _typedValue = value;
                OnSettingChanged(this);
            }
        }

        public override object BoxedValue
        {
            get => Value;
            set => Value = (T)value;
        }
    }

#if !BEPINEX_CORE
    [Obsolete("Use ConfigFile from new Bind overloads instead")]
    public sealed class ConfigWrapper<T>
    {
        public ConfigEntry<T> ConfigEntry { get; }
        public ConfigDefinition Definition => ConfigEntry.Definition;
        public ConfigFile ConfigFile => ConfigEntry.ConfigFile;

        public T Value
        {
            get => ConfigEntry.Value;
            set => ConfigEntry.Value = value;
        }

        public event EventHandler SettingChanged;

        internal ConfigWrapper(ConfigEntry<T> configEntry)
        {
            ConfigEntry = configEntry ?? throw new ArgumentNullException(nameof(configEntry));
            configEntry.ConfigFile.SettingChanged += (sender, args) =>
            {
                if (args.ChangedSetting == configEntry)
                    SettingChanged?.Invoke(sender, args);
            };
        }
    }
#endif

    public class ConfigDefinition : IEquatable<ConfigDefinition>
    {
        static readonly char[] _invalidConfigChars = { '=', '\n', '\t', '\\', '"', '\'', '[', ']' };

        public string Section { get; }
        public string Key { get; }

        public ConfigDefinition(string section, string key)
        {
            CheckInvalidConfigChars(section, nameof(section));
            CheckInvalidConfigChars(key, nameof(key));
            Key = key;
            Section = section;
        }

#if !BEPINEX_CORE
        [Obsolete("description argument is no longer used, put it in a ConfigDescription instead")]
        public ConfigDefinition(string section, string key, string description)
        {
            Key = key ?? "";
            Section = section ?? "";
        }
#endif

        static void CheckInvalidConfigChars(string val, string name)
        {
            if (val == null)
                throw new ArgumentNullException(name);
            if (val != val.Trim())
                throw new ArgumentException("Cannot use whitespace characters at start or end of section and key names", name);
            if (val.IndexOfAny(_invalidConfigChars) >= 0)
                throw new ArgumentException("Cannot use any of the following characters in section and key names: = \\n \\t \\ \" ' [ ]", name);
        }

        public bool Equals(ConfigDefinition other) => other != null && string.Equals(Key, other.Key) && string.Equals(Section, other.Section);
        public override bool Equals(object obj) => obj != null && (ReferenceEquals(this, obj) || Equals(obj as ConfigDefinition));
        public override int GetHashCode() => ((Key?.GetHashCode() ?? 0) * 397) ^ (Section?.GetHashCode() ?? 0);
        public static bool operator ==(ConfigDefinition left, ConfigDefinition right) => Equals(left, right);
        public static bool operator !=(ConfigDefinition left, ConfigDefinition right) => !Equals(left, right);
        public override string ToString() => Section + "." + Key;
    }

    public class ConfigDescription
    {
        public string Description { get; }
        public AcceptableValueBase AcceptableValues { get; }
        public object[] Tags { get; }

        public static ConfigDescription Empty { get; } = new ConfigDescription("", null);

        public ConfigDescription(string description, AcceptableValueBase acceptableValues = null, params object[] tags)
        {
            AcceptableValues = acceptableValues;
            Tags = tags;
            Description = description ?? throw new ArgumentNullException(nameof(description));
        }
    }

    public abstract class AcceptableValueBase
    {
        public Type ValueType { get; }

        protected AcceptableValueBase(Type valueType) => ValueType = valueType;

        public abstract object Clamp(object value);
        public abstract bool IsValid(object value);
        public abstract string ToDescriptionString();
    }

    public class AcceptableValueRange<T> : AcceptableValueBase where T : IComparable
    {
        public virtual T MinValue { get; }
        public virtual T MaxValue { get; }

        public AcceptableValueRange(T minValue, T maxValue) : base(typeof(T))
        {
            if (maxValue == null)
                throw new ArgumentNullException(nameof(maxValue));
            if (minValue == null)
                throw new ArgumentNullException(nameof(minValue));
            if (minValue.CompareTo(maxValue) >= 0)
                throw new ArgumentException("minValue has to be lower than maxValue");
            MinValue = minValue;
            MaxValue = maxValue;
        }

        public override object Clamp(object value) => MinValue.CompareTo(value) > 0 ? MinValue : MaxValue.CompareTo(value) < 0 ? MaxValue : value;
        public override bool IsValid(object value) => MinValue.CompareTo(value) <= 0 && MaxValue.CompareTo(value) >= 0;
        public override string ToDescriptionString() => $"# Acceptable value range: From {MinValue} to {MaxValue}";
    }

    public class AcceptableValueList<T> : AcceptableValueBase where T : IEquatable<T>
    {
        public virtual T[] AcceptableValues { get; }

        public AcceptableValueList(params T[] acceptableValues) : base(typeof(T))
        {
            if (acceptableValues == null)
                throw new ArgumentNullException(nameof(acceptableValues));
            if (acceptableValues.Length == 0)
                throw new ArgumentException("At least one acceptable value is needed", nameof(acceptableValues));
            AcceptableValues = acceptableValues;
        }

        public override object Clamp(object value) => IsValid(value) ? value : AcceptableValues[0];
        public override bool IsValid(object value) => value is T v && AcceptableValues.Any(x => x.Equals(v));
        public override string ToDescriptionString() => "# Acceptable values: " + string.Join(", ", AcceptableValues.Select(x => x.ToString()).ToArray());
    }

    public sealed class SettingChangedEventArgs : EventArgs
    {
        public ConfigEntryBase ChangedSetting { get; }

        public SettingChangedEventArgs(ConfigEntryBase changedSetting) => ChangedSetting = changedSetting;
    }

    public class TypeConverter
    {
        public Func<object, Type, string> ConvertToString { get; set; }
        public Func<string, Type, object> ConvertToObject { get; set; }
    }

    public static class TomlTypeConverter
    {
#if !BEPINEX_CORE
        static bool unityConvertersAdded;
#endif

        static TypeConverter Simple(Func<string, object> parse) => new TypeConverter { ConvertToString = (obj, type) => ((IFormattable)obj).ToString(null, CultureInfo.InvariantCulture), ConvertToObject = (str, type) => parse(str) };

        static readonly Dictionary<Type, TypeConverter> TypeConverters = new Dictionary<Type, TypeConverter>
        {
            // A value that looks like a Windows path keeps its backslashes, as in BepInEx.
            [typeof(string)] = new TypeConverter { ConvertToString = (obj, type) => Escape((string)obj), ConvertToObject = (str, type) => Regex.IsMatch(str, @"^""?\w:\\(?!\\)(?!.+\\\\)") ? str : Unescape(str) },
            [typeof(bool)] = new TypeConverter { ConvertToString = (obj, type) => obj.ToString().ToLowerInvariant(), ConvertToObject = (str, type) => bool.Parse(str) },
            [typeof(byte)] = Simple(s => byte.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(sbyte)] = Simple(s => sbyte.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(short)] = Simple(s => short.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(ushort)] = Simple(s => ushort.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(int)] = Simple(s => int.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(uint)] = Simple(s => uint.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(long)] = Simple(s => long.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(ulong)] = Simple(s => ulong.Parse(s, CultureInfo.InvariantCulture)),
            [typeof(float)] = new TypeConverter { ConvertToString = (obj, type) => ((float)obj).ToString(NumberFormatInfo.InvariantInfo), ConvertToObject = (str, type) => float.Parse(str, NumberFormatInfo.InvariantInfo) },
            [typeof(double)] = new TypeConverter { ConvertToString = (obj, type) => ((double)obj).ToString(NumberFormatInfo.InvariantInfo), ConvertToObject = (str, type) => double.Parse(str, NumberFormatInfo.InvariantInfo) },
            [typeof(decimal)] = new TypeConverter { ConvertToString = (obj, type) => ((decimal)obj).ToString(NumberFormatInfo.InvariantInfo), ConvertToObject = (str, type) => decimal.Parse(str, NumberFormatInfo.InvariantInfo) },
            [typeof(Enum)] = new TypeConverter { ConvertToString = (obj, type) => obj.ToString(), ConvertToObject = (str, type) => Enum.Parse(type, str, true) },
#if !BEPINEX_CORE
            [typeof(KeyboardShortcut)] = new TypeConverter { ConvertToString = (obj, type) => ((KeyboardShortcut)obj).Serialize(), ConvertToObject = (str, type) => KeyboardShortcut.Deserialize(str) },
#endif
        };

        public static string ConvertToString(object value, Type valueType)
            => (GetConverter(valueType) ?? throw new InvalidOperationException($"Cannot convert from type {valueType}")).ConvertToString(value, valueType);

        public static T ConvertToValue<T>(string value) => (T)ConvertToValue(value, typeof(T));

        public static object ConvertToValue(string value, Type valueType)
            => (GetConverter(valueType) ?? throw new InvalidOperationException("Cannot convert to type " + valueType.Name)).ConvertToObject(value, valueType);

        public static TypeConverter GetConverter(Type valueType)
        {
            if (valueType == null)
                throw new ArgumentNullException(nameof(valueType));
            if (valueType.IsEnum)
                return TypeConverters[typeof(Enum)];
#if !BEPINEX_CORE
            if (!TypeConverters.TryGetValue(valueType, out var converter) && !unityConvertersAdded)
            {
                unityConvertersAdded = true;
                try
                {
                    AddUnityConverters();
                }
                catch (Exception ex)
                {
                    Logger.LogWarning("Failed to load UnityEngine Toml converters - " + ex.Message);
                }
                TypeConverters.TryGetValue(valueType, out converter);
            }
#else
            TypeConverters.TryGetValue(valueType, out var converter);
#endif
            return converter;
        }

        public static bool AddConverter(Type type, TypeConverter converter)
        {
            if (type == null)
                throw new ArgumentNullException(nameof(type));
            if (converter == null)
                throw new ArgumentNullException(nameof(converter));
            if (CanConvert(type))
            {
                Logger.LogWarning("Tried to add a TomlConverter when one already exists for type " + type.FullName);
                return false;
            }
            TypeConverters.Add(type, converter);
            return true;
        }

        public static bool CanConvert(Type type) => GetConverter(type) != null;

        public static IEnumerable<Type> GetSupportedTypes() => TypeConverters.Keys;

#if !BEPINEX_CORE
        [MethodImpl(MethodImplOptions.NoInlining)]
        static void AddUnityConverters()
        {
            TypeConverters[typeof(Color)] = new TypeConverter
            {
                ConvertToString = (obj, type) => ColorUtility.ToHtmlStringRGBA((Color)obj),
                ConvertToObject = (str, type) => ColorUtility.TryParseHtmlString("#" + str.Trim('#', ' '), out var color) ? color : throw new FormatException("Invalid color string, expected hex #RRGGBBAA"),
            };
            var json = new TypeConverter { ConvertToString = (obj, type) => JsonUtility.ToJson(obj), ConvertToObject = (str, type) => JsonUtility.FromJson(str, type) };
            TypeConverters[typeof(Vector2)] = json;
            TypeConverters[typeof(Vector3)] = json;
            TypeConverters[typeof(Vector4)] = json;
            TypeConverters[typeof(Quaternion)] = json;
            TypeConverters[typeof(Rect)] = new TypeConverter { ConvertToObject = StringToRect, ConvertToString = RectToString };
        }

        static object StringToRect(string s, Type type)
        {
            var rect = new Rect();
            if (s == null)
                return rect;
            foreach (var part in s.Trim('{', '}').Replace(" ", "").Split(','))
            {
                var pair = part.Split(':');
                if (pair.Length != 2 || !float.TryParse(pair[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                    continue;
                switch (pair[0].Trim('"'))
                {
                    case "x": rect.x = value; break;
                    case "y": rect.y = value; break;
                    case "width": case "z": rect.width = value; break;
                    case "height": case "w": rect.height = value; break;
                }
            }
            return rect;
        }

        static string RectToString(object o, Type type)
        {
            var rect = (Rect)o;
            return string.Format(CultureInfo.InvariantCulture, "{{ \"x\":{0}, \"y\":{1}, \"width\":{2}, \"height\":{3} }}", rect.x, rect.y, rect.width, rect.height);
        }
#endif

        // BepInEx's escaping; a backslash stays a single backslash, so Windows paths survive a round trip.
        static string Escape(string txt)
        {
            if (string.IsNullOrEmpty(txt))
                return string.Empty;
            var sb = new StringBuilder(txt.Length + 2);
            foreach (var c in txt)
            {
                switch (c)
                {
                    case '\0': sb.Append("\\0"); break;
                    case '\a': sb.Append("\\a"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\v': sb.Append("\\v"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\'': sb.Append("\\'"); break;
                    case '"': sb.Append("\\\""); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        static string Unescape(string txt)
        {
            if (string.IsNullOrEmpty(txt))
                return txt;
            var sb = new StringBuilder(txt.Length);
            var i = 0;
            while (i < txt.Length)
            {
                var slash = txt.IndexOf('\\', i);
                if (slash < 0 || slash == txt.Length - 1)
                    slash = txt.Length;
                sb.Append(txt, i, slash - i);
                if (slash >= txt.Length)
                    break;
                var c = txt[slash + 1];
                switch (c)
                {
                    case '0': sb.Append('\0'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'v': sb.Append('\v'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case '\'': sb.Append('\''); break;
                    case '"': sb.Append('"'); break;
                    case '\\': sb.Append('\\'); break;
                    default: sb.Append('\\').Append(c); break;
                }
                i = slash + 2;
            }
            return sb.ToString();
        }
    }

#if !BEPINEX_CORE
    public struct KeyboardShortcut
    {
        public static readonly KeyboardShortcut Empty = new KeyboardShortcut();

        [Obsolete("Use UnityInput.Current.SupportedKeyCodes instead")]
        public static readonly IEnumerable<KeyCode> AllKeyCodes = (KeyCode[])Enum.GetValues(typeof(KeyCode));

        static KeyCode[] _modifierBlockKeyCodes;
        readonly KeyCode[] _allKeys;

        public KeyboardShortcut(KeyCode mainKey, params KeyCode[] modifiers) : this(new[] { mainKey }.Concat(modifiers).ToArray())
        {
            if (mainKey == KeyCode.None && modifiers.Any())
                throw new ArgumentException("Can't set mainKey to KeyCode.None if there are any modifiers");
        }

        KeyboardShortcut(KeyCode[] keys) => _allKeys = SanitizeKeys(keys);

        static KeyCode[] SanitizeKeys(params KeyCode[] keys)
            => keys.Length == 0 || keys[0] == KeyCode.None ? new[] { KeyCode.None } : new[] { keys[0] }.Concat(keys.Skip(1).Distinct().Where(x => x != keys[0]).OrderBy(x => (int)x)).ToArray();

        public KeyCode MainKey => _allKeys != null && _allKeys.Length > 0 ? _allKeys[0] : KeyCode.None;

        public IEnumerable<KeyCode> Modifiers => _allKeys?.Skip(1) ?? Enumerable.Empty<KeyCode>();

        public static KeyboardShortcut Deserialize(string str)
        {
            try
            {
                return new KeyboardShortcut(str.Split(new[] { ' ', '+', ',', ';', '|' }, StringSplitOptions.RemoveEmptyEntries).Select(x => (KeyCode)Enum.Parse(typeof(KeyCode), x)).ToArray());
            }
            catch (SystemException ex)
            {
                Logger.Log(LogLevel.Error, "Failed to read keybind from settings: " + ex.Message);
                return Empty;
            }
        }

        public string Serialize() => _allKeys == null ? string.Empty : string.Join(" + ", _allKeys.Select(x => x.ToString()).ToArray());

        public bool IsDown() => MainKey != KeyCode.None && UnityInput.Current.GetKeyDown(MainKey) && ModifierKeyTest();
        public bool IsPressed() => MainKey != KeyCode.None && UnityInput.Current.GetKey(MainKey) && ModifierKeyTest();
        public bool IsUp() => MainKey != KeyCode.None && UnityInput.Current.GetKeyUp(MainKey) && ModifierKeyTest();

        // Every modifier held, and no other key except mouse buttons.
        bool ModifierKeyTest()
        {
            var allKeys = _allKeys;
            var input = UnityInput.Current;
            var mainKey = MainKey;
            for (var i = 0; i < allKeys.Length; i++)
            {
                var c = allKeys[i];
                if (c != mainKey && !input.GetKey(c))
                    return false;
            }
            var blockKeys = _modifierBlockKeyCodes ??= input.SupportedKeyCodes.Except(new[] { KeyCode.Mouse0, KeyCode.Mouse1, KeyCode.Mouse2, KeyCode.Mouse3, KeyCode.Mouse4, KeyCode.Mouse5, KeyCode.Mouse6, KeyCode.None }).ToArray();
            for (var i = 0; i < blockKeys.Length; i++)
            {
                var c = blockKeys[i];
                if (!input.GetKey(c))
                    continue;
                var allowed = false;
                for (var j = 0; j < allKeys.Length; j++)
                {
                    if (allKeys[j] == c)
                    {
                        allowed = true;
                        break;
                    }
                }
                if (!allowed)
                    return false;
            }
            return true;
        }

        public override string ToString() => MainKey == KeyCode.None ? "Not set" : string.Join(" + ", _allKeys.Select(c => c.ToString()).ToArray());

        public override bool Equals(object obj) => obj is KeyboardShortcut other && MainKey == other.MainKey && Modifiers.SequenceEqual(other.Modifiers);

        public override int GetHashCode() => MainKey == KeyCode.None ? 0 : _allKeys.Aggregate(_allKeys.Length, (current, item) => current * 31 + (int)item);
    }
#endif
}
