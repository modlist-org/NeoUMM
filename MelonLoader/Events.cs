using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace MelonLoader
{
    public delegate void LemonAction();
    public delegate void LemonAction<in T1>(T1 arg1);
    public delegate void LemonAction<in T1, in T2>(T1 arg1, T2 arg2);
    public delegate void LemonAction<in T1, in T2, in T3>(T1 arg1, T2 arg2, T3 arg3);
    public delegate void LemonAction<in T1, in T2, in T3, in T4>(T1 arg1, T2 arg2, T3 arg3, T4 arg4);
    public delegate void LemonAction<in T1, in T2, in T3, in T4, in T5>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5);
    public delegate void LemonAction<in T1, in T2, in T3, in T4, in T5, in T6>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6);
    public delegate void LemonAction<in T1, in T2, in T3, in T4, in T5, in T6, in T7>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7);
    public delegate void LemonAction<in T1, in T2, in T3, in T4, in T5, in T6, in T7, in T8>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8);

    public delegate RT LemonFunc<RT>();
    public delegate RT LemonFunc<in T1, RT>(T1 arg1);
    public delegate RT LemonFunc<in T1, in T2, RT>(T1 arg1, T2 arg2);
    public delegate RT LemonFunc<in T1, in T2, in T3, RT>(T1 arg1, T2 arg2, T3 arg3);
    public delegate RT LemonFunc<in T1, in T2, in T3, in T4, RT>(T1 arg1, T2 arg2, T3 arg3, T4 arg4);
    public delegate RT LemonFunc<in T1, in T2, in T3, in T4, in T5, RT>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5);
    public delegate RT LemonFunc<in T1, in T2, in T3, in T4, in T5, in T6, RT>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6);
    public delegate RT LemonFunc<in T1, in T2, in T3, in T4, in T5, in T6, in T7, RT>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7);
    public delegate RT LemonFunc<in T1, in T2, in T3, in T4, in T5, in T6, in T7, in T8, RT>(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8);

    public abstract class MelonEventBase<T> where T : Delegate
    {
        public class MelonEventSubscriber
        {
            public T del;
            public bool unsubscribeOnFirstInvocation;
            public int priority;
            public MelonAssembly melonAssembly;
            internal LemonAction unsubscribe;
        }

        readonly List<MelonEventSubscriber> actions = new List<MelonEventSubscriber>();
        // Invoke reads a snapshot, so callbacks may subscribe or unsubscribe while it runs.
        MelonEventSubscriber[] cachedActions = new MelonEventSubscriber[0];

        public readonly bool oneTimeUse;

        public bool Disposed { get; private set; }

        public MelonEventBase(bool oneTimeUse = false) => this.oneTimeUse = oneTimeUse;

        public bool CheckIfSubscribed(MethodInfo method, object obj = null)
        {
            lock (actions)
                return actions.Exists(x => x.del.Method == method && (obj == null || x.del.Target == obj));
        }

        public void Subscribe(T action, int priority = 0, bool unsubscribeOnFirstInvocation = false)
        {
            if (Disposed || action == null)
                return;
            lock (actions)
            {
                foreach (var d in action.GetInvocationList())
                {
                    if (CheckIfSubscribed(d.Method, d.Target))
                        continue;
                    var sub = new MelonEventSubscriber { del = (T)(object)d, priority = priority, unsubscribeOnFirstInvocation = unsubscribeOnFirstInvocation, melonAssembly = MelonAssembly.GetMelonAssemblyOfMember(d.Method, d.Target) };
                    sub.unsubscribe = () => Unsubscribe(sub.del);
                    sub.melonAssembly?.OnUnregister.Subscribe(sub.unsubscribe, 0, true);
                    var index = actions.FindIndex(x => priority < x.priority);
                    actions.Insert(index < 0 ? actions.Count : index, sub);
                }
                cachedActions = actions.ToArray();
            }
        }

        public void Unsubscribe(T action)
        {
            if (action == null)
                return;
            foreach (var d in action.GetInvocationList())
                Unsubscribe(d.Method, d.Target);
        }

        public void Unsubscribe(MethodInfo method, object obj = null)
        {
            if (Disposed)
                return;
            if (method.IsStatic)
                obj = null;
            List<MelonEventSubscriber> removed;
            lock (actions)
            {
                removed = actions.FindAll(x => x.del.Method == method && (obj == null || x.del.Target == obj));
                if (removed.Count == 0)
                    return;
                actions.RemoveAll(removed.Contains);
                cachedActions = actions.ToArray();
            }
            // Otherwise each subscribe/unsubscribe cycle leaves a closure on the assembly's OnUnregister.
            foreach (var sub in removed)
                sub.melonAssembly?.OnUnregister.Unsubscribe(sub.unsubscribe);
        }

        public void UnsubscribeAll()
        {
            lock (actions)
            {
                actions.Clear();
                cachedActions = new MelonEventSubscriber[0];
            }
        }

        public MelonEventSubscriber[] GetSubscribers()
        {
            lock (actions)
                return actions.Select(x => new MelonEventSubscriber { del = x.del, unsubscribeOnFirstInvocation = x.unsubscribeOnFirstInvocation, priority = x.priority, melonAssembly = x.melonAssembly }).ToArray();
        }

        protected void Invoke(Action<T> delegateInvoker)
        {
            if (Disposed)
                return;
            foreach (var sub in cachedActions)
            {
                try
                {
                    delegateInvoker(sub.del);
                }
                catch (Exception ex)
                {
                    var melons = sub.melonAssembly?.LoadedMelons;
                    if (melons == null || melons.Count == 0)
                        MelonLogger.Error(ex.ToString());
                    else
                        melons[0].LoggerInstance.Error(ex.ToString());
                }
                if (sub.unsubscribeOnFirstInvocation)
                    Unsubscribe(sub.del);
            }
            if (oneTimeUse)
                Dispose();
        }

        public void Dispose()
        {
            UnsubscribeAll();
            Disposed = true;
        }
    }

    public class MelonEvent : MelonEventBase<LemonAction>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke() => Invoke(x => x());
    }

    public class MelonEvent<T1> : MelonEventBase<LemonAction<T1>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1) => Invoke(x => x(arg1));
    }

    public class MelonEvent<T1, T2> : MelonEventBase<LemonAction<T1, T2>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2) => Invoke(x => x(arg1, arg2));
    }

    public class MelonEvent<T1, T2, T3> : MelonEventBase<LemonAction<T1, T2, T3>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3) => Invoke(x => x(arg1, arg2, arg3));
    }

    public class MelonEvent<T1, T2, T3, T4> : MelonEventBase<LemonAction<T1, T2, T3, T4>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3, T4 arg4) => Invoke(x => x(arg1, arg2, arg3, arg4));
    }

    public class MelonEvent<T1, T2, T3, T4, T5> : MelonEventBase<LemonAction<T1, T2, T3, T4, T5>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5) => Invoke(x => x(arg1, arg2, arg3, arg4, arg5));
    }

    public class MelonEvent<T1, T2, T3, T4, T5, T6> : MelonEventBase<LemonAction<T1, T2, T3, T4, T5, T6>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6) => Invoke(x => x(arg1, arg2, arg3, arg4, arg5, arg6));
    }

    public class MelonEvent<T1, T2, T3, T4, T5, T6, T7> : MelonEventBase<LemonAction<T1, T2, T3, T4, T5, T6, T7>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7) => Invoke(x => x(arg1, arg2, arg3, arg4, arg5, arg6, arg7));
    }

    public class MelonEvent<T1, T2, T3, T4, T5, T6, T7, T8> : MelonEventBase<LemonAction<T1, T2, T3, T4, T5, T6, T7, T8>>
    {
        public MelonEvent(bool oneTimeUse = false) : base(oneTimeUse) { }
        public void Invoke(T1 arg1, T2 arg2, T3 arg3, T4 arg4, T5 arg5, T6 arg6, T7 arg7, T8 arg8) => Invoke(x => x(arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8));
    }

    public static class MelonEvents
    {
        public static readonly MelonEvent OnPreInitialization = new MelonEvent(true);
        public static readonly MelonEvent OnApplicationEarlyStart = new MelonEvent(true);
        public static readonly MelonEvent OnPreModsLoaded = new MelonEvent(true);
        public static readonly MelonEvent OnPreSupportModule = new MelonEvent(true);
        public static readonly MelonEvent OnApplicationStart = new MelonEvent(true);
        public static readonly MelonEvent OnApplicationLateStart = new MelonEvent(true);
        public static readonly MelonEvent OnApplicationDefiniteQuit = new MelonEvent(true);
        public static readonly MelonEvent OnApplicationQuit = new MelonEvent();
        public static readonly MelonEvent OnUpdate = new MelonEvent();
        public static readonly MelonEvent OnFixedUpdate = new MelonEvent();
        public static readonly MelonEvent OnLateUpdate = new MelonEvent();
        public static readonly MelonEvent OnGUI = new MelonEvent();
        public static readonly MelonEvent<int, string> OnSceneWasLoaded = new MelonEvent<int, string>();
        public static readonly MelonEvent<int, string> OnSceneWasInitialized = new MelonEvent<int, string>();
        public static readonly MelonEvent<int, string> OnSceneWasUnloaded = new MelonEvent<int, string>();
        internal static readonly MelonEvent MelonHarmonyEarlyInit = new MelonEvent(true);
        internal static readonly MelonEvent MelonHarmonyInit = new MelonEvent(true);
    }
}
