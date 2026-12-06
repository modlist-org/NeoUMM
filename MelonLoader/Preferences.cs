using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using MelonLoader.Preferences;
using MelonLoader.Utils;

namespace MelonLoader
{
    public static class MelonPreferences
    {
        public static readonly List<MelonPreferences_Category> Categories = new List<MelonPreferences_Category>();
        public static readonly List<MelonPreferences_ReflectiveCategory> ReflectiveCategories = new List<MelonPreferences_ReflectiveCategory>();
        public static readonly MelonEvent<string> OnPreferencesLoaded = new MelonEvent<string>();
        public static readonly MelonEvent<string> OnPreferencesSaved = new MelonEvent<string>();

        internal static readonly List<PrefFile> PrefFiles = new List<PrefFile>();
        static PrefFile defaultFile;

        internal static PrefFile DefaultFile => defaultFile ??= new PrefFile(Path.Combine(MelonEnvironment.UserDataDirectory, "MelonPreferences.cfg"));

        public static void Load()
        {
            foreach (var file in new[] { DefaultFile }.Concat(PrefFiles))
                file.Load();
            foreach (var category in Categories)
                category.Refresh();
            foreach (var category in ReflectiveCategories)
                category.Refresh();
            MelonLogger.Msg("Preferences Loaded!");
        }

        public static void Save()
        {
            foreach (var category in Categories)
                category.WriteToDocument();
            foreach (var category in ReflectiveCategories)
                category.WriteToDocument();
            foreach (var file in new[] { DefaultFile }.Concat(PrefFiles))
                file.Save();
            MelonLogger.Msg("Preferences Saved!");
        }

        public static MelonPreferences_Category CreateCategory(string identifier) => CreateCategory(identifier, null, false, true);

        public static MelonPreferences_Category CreateCategory(string identifier, string display_name = null) => CreateCategory(identifier, display_name, false, true);

        public static MelonPreferences_Category CreateCategory(string identifier, string display_name = null, bool is_hidden = false, bool should_save = true)
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier is null or empty when calling CreateCategory");
            return GetCategory(identifier) ?? new MelonPreferences_Category(identifier, display_name ?? identifier, is_hidden);
        }

        public static MelonPreferences_ReflectiveCategory CreateCategory<T>(string identifier, string display_name = null) where T : new()
            => new MelonPreferences_ReflectiveCategory(typeof(T), identifier, display_name);

        public static MelonPreferences_Entry CreateEntry<T>(string category_identifier, string entry_identifier, T default_value, string display_name, bool is_hidden)
            => CreateEntry(category_identifier, entry_identifier, default_value, display_name, null, is_hidden);

        public static MelonPreferences_Entry<T> CreateEntry<T>(string category_identifier, string entry_identifier, T default_value, string display_name = null, string description = null, bool is_hidden = false, bool dont_save_default = false, ValueValidator validator = null)
        {
            if (string.IsNullOrEmpty(category_identifier))
                throw new Exception("category_identifier is null or empty when calling CreateEntry");
            if (string.IsNullOrEmpty(entry_identifier))
                throw new Exception("entry_identifier is null or empty when calling CreateEntry");
            return CreateCategory(category_identifier).CreateEntry(entry_identifier, default_value, display_name, description, is_hidden, dont_save_default, validator);
        }

        public static MelonPreferences_Category GetCategory(string identifier)
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier is null or empty when calling GetCategory");
            return Categories.Find(x => x.Identifier == identifier);
        }

        public static T GetCategory<T>(string identifier) where T : new()
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier is null or empty when calling GetCategory");
            var category = ReflectiveCategories.Find(x => x.Identifier == identifier);
            return category == null ? default : category.GetValue<T>();
        }

        public static void SaveCategory<T>(string identifier, bool printmsg = true)
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier is null or empty when calling GetCategory");
            ReflectiveCategories.Find(x => x.Identifier == identifier)?.SaveToFile(printmsg);
        }

        public static MelonPreferences_Entry GetEntry(string category_identifier, string entry_identifier) => GetCategory(category_identifier)?.GetEntry(entry_identifier);
        public static MelonPreferences_Entry<T> GetEntry<T>(string category_identifier, string entry_identifier) => GetCategory(category_identifier)?.GetEntry<T>(entry_identifier);
        public static bool HasEntry(string category_identifier, string entry_identifier) => GetEntry(category_identifier, entry_identifier) != null;

        public static void SetEntryValue<T>(string category_identifier, string entry_identifier, T value)
        {
            var entry = GetEntry<T>(category_identifier, entry_identifier);
            if (entry != null)
                entry.Value = value;
        }

        public static T GetEntryValue<T>(string category_identifier, string entry_identifier)
        {
            var entry = GetEntry<T>(category_identifier, entry_identifier);
            return entry == null ? default : entry.Value;
        }

        public static void RemoveCategoryFromFile(string filePath, string categoryName)
        {
            var file = FileFor(filePath);
            file.Load();
            if (file.RemoveTable(categoryName))
                file.Save();
        }

        // One PrefFile per path, so categories sharing a file write one document.
        internal static PrefFile FileFor(string filepath)
        {
            if (string.IsNullOrEmpty(filepath) || SamePath(filepath, DefaultFile.FilePath))
                return DefaultFile;
            var file = PrefFiles.Find(x => SamePath(x.FilePath, filepath));
            if (file == null)
                PrefFiles.Add(file = new PrefFile(filepath));
            return file;
        }

        static readonly StringComparison PathComparison =
            MelonUtils.IsWindows || MelonUtils.IsMac ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        internal static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), PathComparison);

        internal static void LoadFileAndRefresh(PrefFile file, bool printmsg)
        {
            file.Load();
            foreach (var category in Categories.Where(x => x.FileOrDefault == file))
                category.Refresh();
            foreach (var category in ReflectiveCategories.Where(x => x.FileOrDefault == file))
                category.Refresh();
            if (printmsg)
                MelonLogger.Msg("MelonPreferences Loaded from " + file.FilePath);
        }

        internal static void SaveFile(PrefFile file, bool printmsg)
        {
            file.Save();
            if (printmsg)
                MelonLogger.Msg("MelonPreferences Saved to " + file.FilePath);
        }

        // Walks the call stack once when a category is created so the in-game UI can nest it under its owning mod.
        internal static Assembly CallingModAssembly()
        {
            try
            {
                var self = typeof(MelonPreferences).Assembly;
                var frames = new StackTrace(false).GetFrames();
                if (frames == null)
                    return null;
                Assembly fallback = null;
                for (var i = 0; i < frames.Length; i++)
                {
                    var asm = frames[i].GetMethod()?.DeclaringType?.Assembly;
                    if (asm == null || asm == self)
                        continue;
                    if (MelonBase._registeredMelons.Any(m => m.MelonAssembly?.Assembly == asm))
                        return asm;
                    if (fallback == null)
                    {
                        var name = asm.GetName().Name ?? "";
                        if (!name.StartsWith("System", StringComparison.Ordinal) && name != "mscorlib" && name != "netstandard")
                            fallback = asm;
                    }
                }
                return fallback;
            }
            catch
            {
                return null;
            }
        }
    }

    public class MelonPreferences_Category
    {
        public readonly List<MelonPreferences_Entry> Entries = new List<MelonPreferences_Entry>();

        internal PrefFile File;
        internal PrefFile FileOrDefault => File ?? MelonPreferences.DefaultFile;
        internal Assembly OwnerAssembly;

        public string Identifier { get; internal set; }
        public string DisplayName { get; set; }
        public bool IsHidden { get; set; }
        public bool IsInlined { get; set; }

        internal MelonPreferences_Category(string identifier, string display_name, bool is_hidden = false, bool is_inlined = false)
        {
            Identifier = identifier;
            DisplayName = display_name;
            IsHidden = is_hidden;
            IsInlined = is_inlined;
            OwnerAssembly = MelonPreferences.CallingModAssembly();
            MelonPreferences.Categories.Add(this);
        }

        public MelonPreferences_Entry CreateEntry<T>(string identifier, T default_value, string display_name, bool is_hidden)
            => CreateEntry(identifier, default_value, display_name, null, is_hidden, false, null);

        public MelonPreferences_Entry<T> CreateEntry<T>(string identifier, T default_value, string display_name, string description, bool is_hidden, bool dont_save_default, ValueValidator validator)
            => CreateEntry(identifier, default_value, display_name, description, is_hidden, dont_save_default, validator, null);

        public MelonPreferences_Entry<T> CreateEntry<T>(string identifier, T default_value, string display_name = null, string description = null, bool is_hidden = false, bool dont_save_default = false, ValueValidator validator = null, string oldIdentifier = null)
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier is null or empty when calling CreateEntry");
            display_name ??= identifier;
            if (GetEntry(identifier) != null)
                throw new Exception("Calling CreateEntry for " + display_name + " when it Already Exists");
            if (validator != null && !validator.IsValid(default_value))
                throw new ArgumentException($"Default value '{default_value}' is invalid according to the provided ValueValidator!");
            if (oldIdentifier != null)
            {
                if (HasEntry(oldIdentifier))
                    throw new Exception($"Unable to rename '{oldIdentifier}' when it got already loaded");
                RenameEntry(oldIdentifier, identifier);
            }
            var entry = new MelonPreferences_Entry<T>
            {
                Identifier = identifier,
                DisplayName = display_name,
                Description = description,
                IsHidden = is_hidden,
                DontSaveDefault = dont_save_default,
                Category = this,
                DefaultValue = default_value,
                Value = default_value,
                Validator = validator
            };
            FileOrDefault.LoadEntry(entry);
            Entries.Add(entry);
            return entry;
        }

        public bool DeleteEntry(string identifier)
        {
            var entry = GetEntry(identifier);
            if (entry != null)
                Entries.Remove(entry);
            return FileOrDefault.RemoveValue(Identifier, identifier);
        }

        public bool RenameEntry(string identifier, string newIdentifier)
        {
            var entry = GetEntry(identifier);
            if (entry != null)
                entry.Identifier = newIdentifier;
            return FileOrDefault.RenameValue(Identifier, identifier, newIdentifier);
        }

        public MelonPreferences_Entry GetEntry(string identifier)
        {
            if (string.IsNullOrEmpty(identifier))
                throw new Exception("identifier cannot be null or empty when calling GetEntry");
            return Entries.Find(x => x.Identifier == identifier);
        }

        public MelonPreferences_Entry<T> GetEntry<T>(string identifier) => (MelonPreferences_Entry<T>)GetEntry(identifier);
        public bool HasEntry(string identifier) => GetEntry(identifier) != null;

        public void SetFilePath(string filepath) => SetFilePath(filepath, true, true);
        public void SetFilePath(string filepath, bool autoload) => SetFilePath(filepath, autoload, true);

        public void SetFilePath(string filepath, bool autoload, bool printmsg)
        {
            File = string.IsNullOrEmpty(filepath) ? null : MelonPreferences.FileFor(filepath);
            if (autoload)
                MelonPreferences.LoadFileAndRefresh(FileOrDefault, printmsg);
        }

        public void ResetFilePath()
        {
            if (File == null)
                return;
            File = null;
            MelonPreferences.LoadFileAndRefresh(FileOrDefault, true);
        }

        public void SaveToFile(bool printmsg = true)
        {
            WriteToDocument();
            MelonPreferences.SaveFile(FileOrDefault, printmsg);
        }

        public void LoadFromFile(bool printmsg = true) => MelonPreferences.LoadFileAndRefresh(FileOrDefault, printmsg);

        // shortcut: files are not watched for outside edits; call LoadFromFile to pick them up.
        public void DestroyFileWatcher() { }

        internal void Refresh()
        {
            foreach (var entry in Entries)
                FileOrDefault.LoadEntry(entry);
        }

        internal void WriteToDocument()
        {
            foreach (var entry in Entries)
            {
                try
                {
                    entry.CommitEdit();
                    var serialized = entry.BoxedValue != null ? Toml.Write(entry.BoxedValue) : null;
                    if (serialized != null && (!entry.DontSaveDefault || serialized != (entry.BoxedDefaultValue != null ? Toml.Write(entry.BoxedDefaultValue) : null)))
                        FileOrDefault.SetValue(Identifier, entry.Identifier, serialized, entry.Description, entry.Comment);
                    else
                    {
                        // Otherwise the old value stays in the file and comes back on the next load.
                        FileOrDefault.RemoveValue(Identifier, entry.Identifier);
                        FileOrDefault.RemoveTable(Identifier + "." + entry.Identifier);
                    }
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"Preferences entry '{Identifier}.{entry.Identifier}' could not be saved: {ex.Message}");
                }
            }
        }
    }

    public abstract class MelonPreferences_Entry
    {
        public readonly MelonEvent<object, object> OnEntryValueChangedUntyped = new MelonEvent<object, object>();

        public string Identifier { get; internal set; }
        public string DisplayName { get; set; }
        public string Description { get; set; }
        public string Comment { get; set; }
        public bool IsHidden { get; set; }
        public bool DontSaveDefault { get; set; }
        public MelonPreferences_Category Category { get; internal set; }
        public abstract object BoxedValue { get; set; }
        public abstract object BoxedEditedValue { get; set; }
        internal abstract object BoxedDefaultValue { get; }
        public ValueValidator Validator { get; internal set; }

        public event Action OnValueChangedUntyped;

        public string GetExceptionMessage(string submsg) => $"Attempted to {submsg} {DisplayName} when it is a {GetReflectedType().FullName}!";

        public abstract Type GetReflectedType();
        public abstract void ResetToDefault();
        public abstract string GetEditedValueAsString();
        public abstract string GetDefaultValueAsString();
        public abstract string GetValueAsString();

        // Save() takes the edited value before writing, as in MelonLoader.
        internal void CommitEdit() => BoxedValue = BoxedEditedValue;

        protected void FireUntypedValueChanged(object old, object neew)
        {
            OnEntryValueChangedUntyped.Invoke(old, neew);
            OnValueChangedUntyped?.Invoke();
        }
    }

    public class MelonPreferences_Entry<T> : MelonPreferences_Entry
    {
        T myValue;

        public readonly MelonEvent<T, T> OnEntryValueChanged = new MelonEvent<T, T>();

        public T Value
        {
            get => myValue;
            set
            {
                if (Validator != null)
                    value = (T)Validator.EnsureValid(value);
                if (myValue == null && value == null || myValue != null && myValue.Equals(value))
                    return;
                var old = myValue;
                myValue = value;
                EditedValue = myValue;
                OnEntryValueChanged.Invoke(old, value);
                OnValueChanged?.Invoke(old, value);
                FireUntypedValueChanged(old, value);
            }
        }

        public T EditedValue { get; set; }
        public T DefaultValue { get; set; }

        public override object BoxedValue { get => myValue; set => Value = (T)value; }
        public override object BoxedEditedValue { get => EditedValue; set => EditedValue = (T)value; }
        internal override object BoxedDefaultValue => DefaultValue;

        public event Action<T, T> OnValueChanged;

        public override void ResetToDefault() => Value = DefaultValue;
        public override Type GetReflectedType() => typeof(T);
        public override string GetEditedValueAsString() => EditedValue?.ToString();
        public override string GetDefaultValueAsString() => DefaultValue?.ToString();
        public override string GetValueAsString() => Value?.ToString();
    }
}

namespace MelonLoader.Preferences
{
    public abstract class ValueValidator
    {
        public abstract bool IsValid(object value);
        public abstract object EnsureValid(object value);
    }

    public interface IValueRange
    {
        object MinValue { get; }
        object MaxValue { get; }
    }

    public class ValueRange<T> : ValueValidator, IValueRange where T : IComparable
    {
        public T MinValue { get; }
        public T MaxValue { get; }
        object IValueRange.MinValue => MinValue;
        object IValueRange.MaxValue => MaxValue;

        public ValueRange(T minValue, T maxValue)
        {
            if (minValue.CompareTo(maxValue) >= 0)
                throw new ArgumentException($"Min value ({minValue}) must be less than max value ({maxValue})!");
            MinValue = minValue;
            MaxValue = maxValue;
        }

        public override bool IsValid(object value) => MaxValue.CompareTo(value) >= 0 && MinValue.CompareTo(value) <= 0;
        public override object EnsureValid(object value) => MaxValue.CompareTo(value) < 0 ? MaxValue : MinValue.CompareTo(value) > 0 ? MinValue : value;
    }

    public class MelonPreferences_ReflectiveCategory
    {
        readonly Type SystemType;
        object value;
        internal PrefFile File;
        internal PrefFile FileOrDefault => File ?? MelonPreferences.DefaultFile;
        internal Assembly OwnerAssembly;
        internal Type ReflectedType => SystemType;
        internal object CurrentValue => value ??= Activator.CreateInstance(SystemType);

        public string Identifier { get; internal set; }
        public string DisplayName { get; internal set; }

        internal MelonPreferences_ReflectiveCategory(Type type, string identifier, string displayName)
        {
            SystemType = type;
            Identifier = identifier;
            DisplayName = displayName;
            OwnerAssembly = MelonPreferences.CallingModAssembly();
            Refresh();
            MelonPreferences.ReflectiveCategories.Add(this);
        }

        public T GetValue<T>() where T : new()
        {
            if (typeof(T) != SystemType)
                return default;
            return (T)(value ??= Activator.CreateInstance(SystemType));
        }

        public void SetFilePath(string filepath, bool autoload = true, bool printmsg = true)
        {
            File = string.IsNullOrEmpty(filepath) ? null : MelonPreferences.FileFor(filepath);
            if (autoload)
                MelonPreferences.LoadFileAndRefresh(FileOrDefault, printmsg);
        }

        public void ResetFilePath()
        {
            if (File == null)
                return;
            File = null;
            MelonPreferences.LoadFileAndRefresh(FileOrDefault, true);
        }

        public void SaveToFile(bool printmsg = true)
        {
            WriteToDocument();
            MelonPreferences.SaveFile(FileOrDefault, printmsg);
        }

        public void LoadFromFile(bool printmsg = true) => MelonPreferences.LoadFileAndRefresh(FileOrDefault, printmsg);

        public void DestroyFileWatcher() { }

        internal void Refresh()
        {
            var table = FileOrDefault.GetTable(Identifier);
            try
            {
                value = table == null ? Activator.CreateInstance(SystemType) : Toml.To(table, SystemType);
            }
            catch (Exception ex)
            {
                MelonLogger.Warning($"Preferences category '{Identifier}' could not be read, using defaults: {ex.Message}");
                value = Activator.CreateInstance(SystemType);
            }
        }

        internal void WriteToDocument()
        {
            value ??= Activator.CreateInstance(SystemType);
            foreach (var member in Toml.Members(SystemType))
            {
                try
                {
                    FileOrDefault.SetValue(Identifier, member.Name, Toml.Write(Toml.Get(member, value)), null, null);
                }
                catch (Exception ex)
                {
                    MelonLogger.Warning($"Preferences value '{Identifier}.{member.Name}' could not be saved: {ex.Message}");
                }
            }
        }
    }
}
