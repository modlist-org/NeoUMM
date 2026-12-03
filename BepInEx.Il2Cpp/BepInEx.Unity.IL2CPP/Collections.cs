using System;
using System.Collections;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Attributes;
using Il2CppInterop.Runtime.Injection;
using Il2CppInterop.Runtime.InteropTypes;
using Logger = BepInEx.Logging.Logger;

namespace BepInEx.Unity.IL2CPP.Utils.Collections
{
    public static class CollectionExtensions
    {
        public static Il2CppSystem.Collections.IEnumerator WrapToIl2Cpp(this IEnumerator self)
        {
            if (self == null)
                throw new ArgumentNullException(nameof(self));
            ManagedEnumerator.EnsureRegistered();
            return new ManagedEnumerator(self).Cast<Il2CppSystem.Collections.IEnumerator>();
        }
    }

    /// <summary>Wraps a managed IEnumerator so IL2CPP Unity StartCoroutine can drive it.</summary>
    public class ManagedEnumerator : Il2CppSystem.Object
    {
        static readonly object registerLock = new object();
        static volatile bool registered;
        readonly IEnumerator enumerator;

        public ManagedEnumerator(IntPtr ptr) : base(ptr) { }

        public ManagedEnumerator(IEnumerator enumerator) : base(ClassInjector.DerivedConstructorPointer<ManagedEnumerator>())
        {
            ClassInjector.DerivedConstructorBody(this);
            this.enumerator = enumerator ?? throw new ArgumentNullException(nameof(enumerator));
        }

        [HideFromIl2Cpp]
        internal static void EnsureRegistered()
        {
            if (registered)
                return;
            lock (registerLock)
            {
                if (registered)
                    return;
                if (!ClassInjector.IsTypeRegisteredInIl2Cpp<ManagedEnumerator>())
                {
                    ClassInjector.RegisterTypeInIl2Cpp<ManagedEnumerator>(new RegisterTypeOptions
                    {
                        Interfaces = new[] { typeof(Il2CppSystem.Collections.IEnumerator) }
                    });
                }
                registered = true;
            }
        }

        public Il2CppSystem.Object Current
        {
            get
            {
                var current = enumerator?.Current;
                return current switch
                {
                    null => null,
                    Il2CppObjectBase il2cppObj => il2cppObj.Cast<Il2CppSystem.Object>(),
                    IEnumerator nested => nested.WrapToIl2Cpp().Cast<Il2CppSystem.Object>(),
                    _ => null,
                };
            }
        }

        public bool MoveNext()
        {
            if (enumerator == null)
                return false;
            try
            {
                return enumerator.MoveNext();
            }
            catch (Exception ex)
            {
                Logger.LogError($"Unhandled exception in coroutine: {ex}");
                return false;
            }
        }

        public void Reset() => enumerator?.Reset();
    }
}
