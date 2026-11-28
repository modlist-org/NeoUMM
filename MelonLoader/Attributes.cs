using System;
using System.Linq;
using System.Runtime.CompilerServices;
using MelonLoader.Logging;
using Semver;
#if IL2CPP
using Il2CppInterop.Runtime.Injection;
[assembly: InternalsVisibleTo("Il2CppRuntime.Tests")]
#endif

namespace MelonLoader
{
    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonInfoAttribute : Attribute
    {
        public Type SystemType { get; internal set; }
        public string Name { get; internal set; }
        public string Version { get; internal set; }
        public SemVersion SemanticVersion { get; internal set; }
        public string Author { get; internal set; }
        public string DownloadLink { get; internal set; }

        public MelonInfoAttribute(Type type, string name, string version, string author, string downloadLink = null)
        {
            SystemType = type ?? throw new ArgumentNullException(nameof(type));
            Name = name ?? "UNKNOWN";
            Author = author ?? "UNKNOWN";
            DownloadLink = downloadLink;
            Version = string.IsNullOrEmpty(version) ? "1.0.0" : version;
            if (SemVersion.TryParse(Version, out var semver))
                SemanticVersion = semver;
        }

        public MelonInfoAttribute(Type type, string name, int versionMajor, int versionMinor, int versionRevision, string versionIdentifier, string author, string downloadLink = null)
            : this(type, name, $"{versionMajor}.{versionMinor}.{versionRevision}{versionIdentifier}", author, downloadLink) { }

        public MelonInfoAttribute(Type type, string name, int versionMajor, int versionMinor, int versionRevision, string author, string downloadLink = null)
            : this(type, name, versionMajor, versionMinor, versionRevision, null, author, downloadLink) { }
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public class MelonGameAttribute : Attribute
    {
        public string Developer { get; internal set; }
        public string Name { get; internal set; }
        public bool Universal => string.IsNullOrEmpty(Developer) || Developer == "UNKNOWN" || string.IsNullOrEmpty(Name) || Name == "UNKNOWN";

        public MelonGameAttribute(string developer = null, string name = null)
        {
            Developer = developer;
            Name = name;
        }

        public bool IsCompatible(string developer, string gameName) => Universal || developer == Developer && gameName == Name && !string.IsNullOrEmpty(gameName);
        public bool IsCompatible(MelonGameAttribute att) => IsCompatibleBecauseUniversal(att) || att.Developer == Developer && att.Name == Name;
        public bool IsCompatibleBecauseUniversal(MelonGameAttribute att) => att == null || Universal || att.Universal;
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public class MelonProcessAttribute : Attribute
    {
        public string EXE_Name { get; internal set; }
        public bool Universal => string.IsNullOrEmpty(EXE_Name);

        public MelonProcessAttribute(string exe_name = null) => EXE_Name = RemoveExtension(exe_name);

        public bool IsCompatible(string processName) => Universal || string.IsNullOrEmpty(processName) || RemoveExtension(processName) == EXE_Name;

        static string RemoveExtension(string name) => name != null && name.EndsWith(".exe") ? name.Remove(name.Length - 4) : name;
    }

    [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
    public class MelonGameVersionAttribute : Attribute
    {
        public string Version { get; internal set; }
        public bool Universal => string.IsNullOrEmpty(Version);

        public MelonGameVersionAttribute(string version = null) => Version = version;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonPlatformAttribute : Attribute
    {
        public enum CompatiblePlatforms { UNIVERSAL, WINDOWS_X86, WINDOWS_X64, ANDROID, LINUX, MAC }

        public CompatiblePlatforms[] Platforms { get; internal set; }

        public MelonPlatformAttribute(params CompatiblePlatforms[] platforms) => Platforms = platforms;

        public bool IsCompatible(CompatiblePlatforms platform) => Platforms == null || Platforms.Length == 0 || Platforms.Contains(platform);
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonPlatformDomainAttribute : Attribute
    {
        public enum CompatibleDomains { UNIVERSAL, MONO, IL2CPP }

        public CompatibleDomains Domain { get; internal set; }

        public MelonPlatformDomainAttribute(CompatibleDomains domain = CompatibleDomains.UNIVERSAL) => Domain = domain;

        public bool IsCompatible(CompatibleDomains domain) => Domain == CompatibleDomains.UNIVERSAL || domain == CompatibleDomains.UNIVERSAL || Domain == domain;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonColorAttribute : Attribute
    {
        public ConsoleColor Color
        {
            get => DrawingColor.ToConsoleColor();
            set => DrawingColor = ColorARGB.FromConsoleColor(value);
        }

        public ColorARGB DrawingColor { get; internal set; }

        public MelonColorAttribute() => DrawingColor = MelonLogger.DefaultTextColor;
        public MelonColorAttribute(ConsoleColor color) => DrawingColor = color == ConsoleColor.Black ? MelonLogger.DefaultMelonColor : ColorARGB.FromConsoleColor(color);
        public MelonColorAttribute(int alpha, int red, int green, int blue) => DrawingColor = ColorARGB.FromArgb((byte)alpha, (byte)red, (byte)green, (byte)blue);
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonAuthorColorAttribute : Attribute
    {
        public ConsoleColor Color
        {
            get => DrawingColor.ToConsoleColor();
            set => DrawingColor = ColorARGB.FromConsoleColor(value);
        }

        public ColorARGB DrawingColor { get; internal set; }

        public MelonAuthorColorAttribute() => DrawingColor = MelonLogger.DefaultTextColor;
        public MelonAuthorColorAttribute(ConsoleColor color) => DrawingColor = color == ConsoleColor.Black ? MelonLogger.DefaultTextColor : ColorARGB.FromConsoleColor(color);
        public MelonAuthorColorAttribute(int alpha, int red, int green, int blue) => DrawingColor = ColorARGB.FromArgb((byte)alpha, (byte)red, (byte)green, (byte)blue);
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonPriorityAttribute : Attribute
    {
        public int Priority;

        public MelonPriorityAttribute(int priority = 0) => Priority = priority;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonIDAttribute : Attribute
    {
        public string ID { get; internal set; }

        public MelonIDAttribute(string id) => ID = id;
        public MelonIDAttribute(int id) => ID = id.ToString();
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonAdditionalCreditsAttribute : Attribute
    {
        public string Credits { get; internal set; }

        public MelonAdditionalCreditsAttribute(string credits) => Credits = credits;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonAdditionalDependenciesAttribute : Attribute
    {
        public string[] AssemblyNames { get; internal set; }

        public MelonAdditionalDependenciesAttribute(params string[] assemblyNames) => AssemblyNames = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonOptionalDependenciesAttribute : Attribute
    {
        public string[] AssemblyNames { get; internal set; }

        public MelonOptionalDependenciesAttribute(params string[] assemblyNames) => AssemblyNames = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class MelonIncompatibleAssembliesAttribute : Attribute
    {
        public string[] AssemblyNames { get; internal set; }

        public MelonIncompatibleAssembliesAttribute(params string[] assemblyNames) => AssemblyNames = assemblyNames;
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class HarmonyDontPatchAllAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class VerifyLoaderVersionAttribute : Attribute
    {
        public SemVersion SemVer { get; private set; }
        public int Major => SemVer.Major;
        public int Minor => SemVer.Minor;
        public int Patch => SemVer.Patch;
        public string Prerelease => SemVer.Prerelease;
        public bool IsMinimum { get; private set; }

        VerifyLoaderVersionAttribute(SemVersion semver, bool is_minimum)
        {
            SemVer = semver;
            IsMinimum = is_minimum;
        }

        public VerifyLoaderVersionAttribute(int major, int minor, int patch) : this(new SemVersion(major, minor, patch), false) { }
        public VerifyLoaderVersionAttribute(int major, int minor, int patch, string prerelease, bool is_minimum = false) : this(new SemVersion(major, minor, patch, prerelease), is_minimum) { }
        public VerifyLoaderVersionAttribute(int major, int minor, int patch, bool is_minimum) : this(new SemVersion(major, minor, patch), is_minimum) { }
        public VerifyLoaderVersionAttribute(string version) : this(version, false) { }
        public VerifyLoaderVersionAttribute(string version, bool is_minimum) : this(SemVersion.Parse(version), is_minimum) { }

        public bool IsCompatible(SemVersion version) => SemVer == null || version == null || (IsMinimum ? SemVer <= version : SemVer == version);
        public bool IsCompatible(string version) => !SemVersion.TryParse(version, out var semver) || IsCompatible(semver);
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class VerifyLoaderBuildAttribute : Attribute
    {
        public string HashCode { get; internal set; }

        public VerifyLoaderBuildAttribute(string hashcode) => HashCode = hashcode;

        // This is not MelonLoader's build, so no hash matches; an unset hash accepts any build.
        public bool IsCompatible(string hashCode) => string.IsNullOrEmpty(HashCode) || string.IsNullOrEmpty(hashCode) || HashCode == hashCode;
    }

    /// <summary>Registers a managed class with Il2CppInterop on IL2CPP builds; no-op on Mono.</summary>
    [AttributeUsage(AttributeTargets.Class)]
    public class RegisterTypeInIl2Cpp : Attribute
    {
        internal bool _logSuccess;

        public RegisterTypeInIl2Cpp() => _logSuccess = true;
        public RegisterTypeInIl2Cpp(bool logSuccess) => _logSuccess = logSuccess;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void Register()
        {
#if IL2CPP
            RegisterAssembly(System.Reflection.Assembly.GetCallingAssembly());
#endif
        }

        public static void RegisterAssembly(System.Reflection.Assembly asm)
        {
#if IL2CPP
            if (asm == null)
                return;
            foreach (var type in asm.GetValidTypes())
                RegisterAttributedType(type);
#endif
        }

#if IL2CPP
        internal static void CollectAttributedTypes(Type type, Action<Type, RegisterTypeInIl2Cpp> register)
        {
            // Skip static classes (abstract + sealed) and open generics, but keep non-static abstract bases so subclasses inherit them.
            if (type == null || (type.IsAbstract && type.IsSealed) || type.IsGenericTypeDefinition)
                return;
            object[] attrs;
            try
            {
                attrs = type.GetCustomAttributes(typeof(RegisterTypeInIl2Cpp), false);
            }
            catch (Exception)
            {
                return;
            }
            if (attrs == null || attrs.Length == 0)
                return;
            var attr = (RegisterTypeInIl2Cpp)attrs[0];
            if (type.BaseType != null && type.BaseType != typeof(object))
                CollectAttributedTypes(type.BaseType, register);
            register(type, attr);
        }

        static void RegisterAttributedType(Type type)
        {
            CollectAttributedTypes(type, (t, attr) =>
            {
                if (ClassInjector.IsTypeRegisteredInIl2Cpp(t))
                    return;
                try
                {
                    ClassInjector.RegisterTypeInIl2Cpp(t, new RegisterTypeOptions { LogSuccess = attr._logSuccess });
                }
                catch (Exception ex)
                {
                    MelonLogger.Error($"Failed to register type '{t.FullName}' in IL2CPP:\n{ex}");
                }
            });
        }
#endif
    }
}
