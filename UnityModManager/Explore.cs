using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using UnityEngine;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        /// <summary>
        /// The NeoUMM installer's copy in the game folder (NeoUMM/bin/neoumm), which the installer puts there. Finding,
        /// installing and updating mods is its work; the window only asks it and shows the answer. Mono can't unload a
        /// mod, so what it installs while the game runs is queued, and applied as the next start begins.
        /// </summary>
        internal static class Installer
        {
            static string root => GameRootDir;
            static string program => Path.Combine(Path.Combine(Path.Combine(root, "NeoUMM"), "bin"), Path.DirectorySeparatorChar == '\\' ? "neoumm.exe" : "neoumm");
            static readonly Queue<Action> done = new Queue<Action>();

            public static bool Available => File.Exists(program);

            /// <summary>What the last start applied, for the log (the logger isn't up yet when it runs).</summary>
            public static string BootLog;

            // An argument as one word: without the characters that would end it. Callers put values after "--" or as
            // "--option=value", so one starting with '-' can't become a flag.
            public static string Word(string text) => "\"" + (text ?? "").Replace("\"", "").Replace("\\", "").Trim() + "\"";

            static int Run(string args, int timeout, out string output, out string error)
            {
                // Avoid a trailing backslash escaping the closing quote in Windows argv parsing.
                var gameArg = root.Length > 3 ? root.TrimEnd('\\', '/') : root.EndsWith("\\", StringComparison.Ordinal) ? root + "\\" : root;
                var info = new ProcessStartInfo(program, "--cli --game \"" + gameArg + "\" " + args)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    WorkingDirectory = root,
                };
                using (var p = Process.Start(info))
                {
                    // Both are read as they come: a full pipe nobody reads would stop the program.
                    var err = new StringBuilder();
                    p.ErrorDataReceived += (s, e) => { if (e.Data != null) lock (err) err.AppendLine(e.Data); };
                    p.BeginErrorReadLine();
                    string text = null;
                    var read = new Thread(() => { try { text = p.StandardOutput.ReadToEnd(); } catch (Exception) { } }) { IsBackground = true };
                    read.Start();
                    if (!p.WaitForExit(timeout))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        output = "";
                        error = "timed out";
                        return -1;
                    }
                    p.WaitForExit();
                    read.Join(2000);
                    output = text ?? "";
                    lock (err) error = err.ToString().Trim();
                    return p.ExitCode;
                }
            }

            /// <summary>Runs a command in the background; <paramref name="then"/> gets (worked, output or error) on the main thread.</summary>
            public static void Ask(string args, Action<bool, string> then)
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    bool ok;
                    string text;
                    try
                    {
                        ok = Run(args, 120000, out var output, out var error) == 0;
                        text = ok ? output : error;
                    }
                    catch (Exception e)
                    {
                        ok = false;
                        text = e.Message;
                    }
                    lock (done) done.Enqueue(() => then(ok, text));
                });
            }

            /// <summary>Hands finished commands to their callers. Called every frame.</summary>
            public static void Poll()
            {
                while (true)
                {
                    Action next;
                    lock (done)
                    {
                        if (done.Count == 0)
                            return;
                        next = done.Dequeue();
                    }
                    try
                    {
                        next();
                    }
                    catch (Exception e)
                    {
                        Logger.LogException("Installer", e);
                    }
                }
            }

            /// <summary>Starts a detached helper process without waiting or redirecting streams.</summary>
            public static bool StartDetached(string args)
            {
                try
                {
                    if (!Available)
                        return false;
                    var gameArg = root.Length > 3 ? root.TrimEnd('\\', '/') : root.EndsWith("\\", StringComparison.Ordinal) ? root + "\\" : root;
                    var info = new ProcessStartInfo(program, "--cli --game \"" + gameArg + "\" " + args)
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        WorkingDirectory = root,
                    };
                    using (var p = Process.Start(info))
                        return p != null;
                }
                catch (Exception e)
                {
                    Logger.LogException("Installer.StartDetached", e);
                    return false;
                }
            }

            /// <summary>
            /// Applies what was queued while the game ran (installs, updates, removals). Called as the game starts, before
            /// any mod is read, so nothing it replaces is in use.
            /// </summary>
            public static void ApplyQueued()
            {
                try
                {
                    if (!Available || !File.Exists(Path.Combine(Path.Combine(root, "NeoUMM"), "pending.json")))
                        return;
                    var code = Run("apply-pending --boot", 60000, out var output, out var error);
                    BootLog = code == 0 ? output.Trim() : "Could not apply queued changes: " + error;
                }
                catch (Exception e)
                {
                    BootLog = "Could not apply queued changes: " + e.Message;
                }
            }
        }

        public partial class UI
        {
            // The installer's answers, read by TinyJson: the names are its JSON keys.
#pragma warning disable 0649
            class FoundBranch
            {
                public string name;
                public bool @default;
            }

            class FoundMod
            {
                // branch: the one the installed mod follows, or the one an install takes when none is picked.
                public string provider, slug, name, version, summary, author, installed, branch;
                public bool compatible, queued;
                public List<FoundBranch> branches;
            }

            class FoundProvider
            {
                public string id, name;
            }

            class FoundPage
            {
                public List<FoundMod> mods;
                public bool more;
                public int pages;
                public List<string> errors;
                public List<FoundProvider> providers;
            }

            class FoundUpdate
            {
                public string slug, name, from, to, error;
                public bool queued;
            }

            class FoundUpdates
            {
                public List<FoundUpdate> updates;
            }

            class FoundRelease
            {
                public string version, url;
            }

            class GitHubLatestRelease
            {
                public string tag_name, html_url;
            }
#pragma warning restore 0649

            static readonly FoundMod[] noMods = new FoundMod[0];

            // mExploreProvider: the id of the provider searched, or empty for all of them.
            string mExploreQuery = "", mExploreError, mExploreProvider = "";
            FoundMod[] mExplore;
            FoundProvider[] mProviders = new FoundProvider[0];
            int mExplorePage = 1, mExplorePages, mExploreRequest;
            bool mExploreMore, mExploreBusy;
            // Installs asked for in this run: slug to null (working), "" (queued) or the error.
            readonly Dictionary<string, string> mInstalls = new Dictionary<string, string>();
            // The branch picked for a mod in this run: slug to its name.
            readonly Dictionary<string, string> mBranches = new Dictionary<string, string>();

            // Updates the installer knows of (mods it installed), and whether a check or an install of them runs.
            FoundUpdate[] mUpdates = new FoundUpdate[0];
            bool mUpdatesBusy;
            // A NeoUMM release newer than this one, which the installer updates to.
            string mNewRelease;
            string mNewReleaseUrl;
            bool mReleaseUpdating;
            bool mReleaseQueued;
            static bool mPendingWatcherStarted;

            const string LatestReleaseApi = "https://api.github.com/repos/modlist-org/NeoUMM/releases/latest";

            internal static bool TryParseGitHubRelease(string json, Version current, out string newVersion, out string releaseUrl)
            {
                newVersion = null;
                releaseUrl = null;
                if (string.IsNullOrEmpty(json))
                    return false;
                try
                {
                    var found = TinyJson.JSONParser.FromJson<GitHubLatestRelease>(json);
                    var raw = found?.tag_name?.TrimStart('v', 'V');
                    if (string.IsNullOrEmpty(raw))
                        return false;
                    if (ParseVersion(raw) <= current)
                        return false;
                    newVersion = raw;
                    releaseUrl = !string.IsNullOrEmpty(found.html_url) ? found.html_url : "https://github.com/modlist-org/NeoUMM/releases/latest";
                    return true;
                }
                catch
                {
                    return false;
                }
            }

            void Explore(int page)
            {
                mExploreBusy = true;
                mExploreError = null;
                var request = ++mExploreRequest;
                var provider = mExploreProvider.Length > 0 ? " --provider=" + Installer.Word(mExploreProvider) : "";
                Installer.Ask("--json search --page " + page + provider + " -- " + Installer.Word(mExploreQuery), (ok, text) =>
                {
                    // Answers can come out of order: only the last search's counts.
                    if (request != mExploreRequest)
                        return;
                    mExploreBusy = false;
                    FoundPage found = null;
                    if (ok)
                        found = TinyJson.JSONParser.FromJson<FoundPage>(text);
                    if (found == null || found.mods == null)
                    {
                        mExploreError = ok ? "Could not read the answer." : text;
                        mExplore = mExplore ?? noMods;
                        return;
                    }
                    mExplore = found.mods.ToArray();
                    mExplorePage = page;
                    mExplorePages = found.pages;
                    mExploreMore = found.more;
                    // An older installer doesn't name them: then there is nothing to pick.
                    if (found.providers != null)
                        mProviders = found.providers.ToArray();
                    if (found.errors != null && found.errors.Count > 0)
                        mExploreError = string.Join("\n", found.errors.ToArray());
                    var exploreTab = Array.IndexOf(tabs, "Explore");
                    if (exploreTab >= 0 && exploreTab < mScrollPosition.Length)
                        mScrollPosition[exploreTab] = Vector2.zero;
                });
            }

            // From the branch picked for it, which it follows from then on; unpicked, the installer chooses.
#if IL2CPP
            [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
#endif
            void Install(FoundMod mod)
            {
                if (mod == null || string.IsNullOrEmpty(mod.slug))
                    return;
                mInstalls[mod.slug] = null;
                var branch = mBranches.TryGetValue(mod.slug, out var picked) ? " --branch=" + Installer.Word(picked) : "";
                Installer.Ask("install --provider=" + Installer.Word(mod.provider) + branch + " -- " + Installer.Word(mod.slug), (ok, text) =>
                {
                    mInstalls[mod.slug] = ok ? "" : (string.IsNullOrEmpty(text) ? "failed" : text);
                    if (!ok)
                        Logger.Error($"Installing {mod.name}: {text}");
                });
            }

            /// <summary>Asks the installer for updates of the mods it installed; <paramref name="install"/> also queues them.</summary>
            void CheckInstallerUpdates(bool install)
            {
                if (!Installer.Available || mUpdatesBusy)
                    return;
                mUpdatesBusy = true;
                Installer.Ask("--json update" + (install ? " --all" : ""), (ok, text) =>
                {
                    mUpdatesBusy = false;
                    var found = ok ? TinyJson.JSONParser.FromJson<FoundUpdates>(text) : null;
                    if (found == null || found.updates == null)
                    {
                        Logger.Log("Could not check mod updates with the installer: " + text);
                        return;
                    }
                    Params.LastUpdateCheck = DateTime.Now;
                    mUpdates = found.updates.ToArray();
                    foreach (var u in mUpdates)
                        Logger.Log(!string.IsNullOrEmpty(u.error) ? $"Update of {u.name} failed: {u.error}" : $"Update: {u.name} {u.from} -> {u.to}" + (u.queued ? " (installed at the next start)" : ""));
                });
            }

            /// <summary>Checks for a newer NeoUMM release via the installer, falling back to GitHub Releases directly.</summary>
            void CheckRelease()
            {
                if (!Installer.Available)
                {
                    CheckReleaseDirect();
                    return;
                }
                Installer.Ask("--json release", (ok, text) =>
                {
                    var found = ok ? TinyJson.JSONParser.FromJson<FoundRelease>(text) : null;
                    if (found == null || string.IsNullOrEmpty(found.version))
                    {
                        Logger.Log("Could not check for a NeoUMM release with the installer: " + text);
                        CheckReleaseDirect();
                        return;
                    }
                    if (ParseVersion(found.version) > version)
                    {
                        mNewRelease = found.version;
                        mNewReleaseUrl = !string.IsNullOrEmpty(found.url) ? found.url : "https://github.com/modlist-org/NeoUMM/releases/latest";
                        Logger.Log($"NeoUMM {found.version} is out: {mNewReleaseUrl}");
                        if (Params.AutoUpdate && Installer.Available)
                            UpdateNeoUMM();
                    }
                });
            }

            /// <summary>Updates the bundled helper to the latest release, queues the runtime update, and starts a watcher to apply it on exit.</summary>
            void UpdateNeoUMM()
            {
                if (!Installer.Available || mReleaseUpdating || mReleaseQueued)
                    return;
                mReleaseUpdating = true;
                var target = mNewRelease;
                Logger.Log($"Updating NeoUMM to {target}...");
                Installer.Ask("self-update", (ok, text) =>
                {
                    if (!ok)
                    {
                        mReleaseUpdating = false;
                        Logger.Error($"NeoUMM self-update failed: {text}");
                        return;
                    }
                    Installer.Ask("runtime", (ok2, text2) =>
                    {
                        mReleaseUpdating = false;
                        if (!ok2)
                        {
                            Logger.Error($"NeoUMM runtime update failed: {text2}");
                            return;
                        }
                        mReleaseQueued = true;
                        if (!mPendingWatcherStarted)
                            mPendingWatcherStarted = Installer.StartDetached("apply-pending --wait-close");
                        Logger.Log($"NeoUMM {target} update queued (will apply when the game closes).");
                    });
                });
            }

            void CheckReleaseDirect()
            {
                Action<string, string> handle = (json, _) =>
                {
                    if (TryParseGitHubRelease(json, version, out var ver, out var url))
                    {
                        mNewRelease = ver;
                        mNewReleaseUrl = url;
                        Logger.Log($"NeoUMM {ver} is out: {url}");
                    }
                };
#if IL2CPP
                DownloadStringAsync(LatestReleaseApi, handle);
#else
                if (unityVersion < new Version(5, 4))
                    StartCoroutine(DownloadString_5_3(LatestReleaseApi, (json, u) => handle(json, u)));
                else
                    StartCoroutine(DownloadString(LatestReleaseApi, (json, u) => handle(json, u)));
#endif
            }

            // Above the mod list: a newer NeoUMM, what can be updated, or what the next start will install.
            void DrawUpdates()
            {
                var newRelease = mNewRelease;
                var newReleaseUrl = mNewReleaseUrl;
                if (newRelease != null)
                {
                    GUILayout.BeginHorizontal();
                    if (mReleaseQueued)
                    {
                        IconLabel(Icon.Update, T("updates.neoumm_queued", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                    }
                    else if (mReleaseUpdating)
                    {
                        IconLabel(Icon.Update, T("updates.neoumm_updating", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        GUILayout.Label(T("working"), inlineMuted, GUILayout.ExpandWidth(false));
                    }
                    else if (Installer.Available)
                    {
                        IconLabel(Icon.Update, T("updates.neoumm_available", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        if (IconButton(Icon.Install, T("update"), chip, GUILayout.ExpandWidth(false)))
                            UpdateNeoUMM();
                    }
                    else
                    {
                        IconLabel(Icon.Update, T("updates.neoumm", "version", newRelease), inlineAccent, GUILayout.ExpandWidth(false));
                        GUILayout.FlexibleSpace();
                        if (!string.IsNullOrEmpty(newReleaseUrl) && IconButton(Icon.External, T("update"), chip, GUILayout.ExpandWidth(false)))
                            Application.OpenURL(newReleaseUrl);
                    }
                    GUILayout.EndHorizontal();
                    GUILayout.Space(Scale(6));
                }
                if (mUpdates.Length == 0)
                    return;
                var waiting = Array.FindAll(mUpdates, u => !u.queued);
                GUILayout.BeginHorizontal();
                if (waiting.Length == 0)
                {
                    IconLabel(Icon.Update, Tn("updates.queued", mUpdates.Length), inlineAccent, GUILayout.ExpandWidth(false));
                }
                else
                {
                    var names = string.Join(", ", Array.ConvertAll(waiting, u => $"{u.name} {u.to}"));
                    IconLabel(Icon.Update, T("updates.list", "mods", names), inlineAccent, GUILayout.ExpandWidth(false));
                    GUILayout.FlexibleSpace();
                    if (mUpdatesBusy)
                        GUILayout.Label(T("working"), inlineMuted, GUILayout.ExpandWidth(false));
                    else if (IconButton(Icon.Install, T("update_all"), chip, GUILayout.ExpandWidth(false)))
                        CheckInstallerUpdates(true);
                }
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(6));
            }

            void DrawExplore(int tabId)
            {
                GUILayout.Space(Scale(14));
                if (!Installer.Available)
                {
                    GUILayout.Label(T("explore.need_installer"), muted);
                    return;
                }
                if (mExplore == null && !mExploreBusy)
                    Explore(1);

                var e = Event.current;
                var enter = e.type == EventType.KeyDown && (e.keyCode == KeyCode.Return || e.keyCode == KeyCode.KeypadEnter) && GUI.GetNameOfFocusedControl() == "umm explore";
                if (enter)
                    e.Use();
                GUILayout.BeginHorizontal();
                GUI.SetNextControlName("umm explore");
                var field = WithIcon(search);
                mExploreQuery = GUILayout.TextField(mExploreQuery, field, GUILayout.Width(Scale(280)));
                var fieldRect = GUILayoutUtility.GetLastRect();
                DrawIcon(Icon.Search, fieldRect.x + field.padding.left, fieldRect.center.y, search, cText3);
                if (mExploreQuery.Length == 0 && e.type == EventType.Repaint && GUI.GetNameOfFocusedControl() != "umm explore")
                    GUI.Label(fieldRect, T("explore.find"), WithIcon(placeholder));
                if (enter)
                    Explore(1);
                if (mProviders.Length > 1)
                {
                    GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                    if (GUILayout.Toggle(mExploreProvider.Length == 0, T("explore.all"), segment, GUILayout.ExpandWidth(false)) && mExploreProvider.Length > 0)
                    {
                        mExploreProvider = "";
                        Explore(1);
                    }
                    foreach (var p in mProviders)
                        if (GUILayout.Toggle(p.id == mExploreProvider, p.name, segment, GUILayout.ExpandWidth(false)) && p.id != mExploreProvider)
                        {
                            mExploreProvider = p.id;
                            Explore(1);
                        }
                    GUILayout.EndHorizontal();
                }
                GUILayout.FlexibleSpace();
                if (mExploreBusy)
                    GUILayout.Label(T("loading"), inlineMuted, GUILayout.ExpandWidth(false));
                if (IconButton(Icon.Reload, T("refresh"), chip, GUILayout.ExpandWidth(false)))
                    Explore(1);
                GUILayout.EndHorizontal();
                GUILayout.Space(Scale(6));

                mScrollPosition[tabId] = GUILayout.BeginScrollView(mScrollPosition[tabId]);
                if (mExploreError != null)
                    GUILayout.Label($"<color={Html(cDanger)}>{mExploreError}</color>", detail);
                var mods = mExplore ?? noMods;
                for (var i = 0; i < mods.Length; i++)
                {
                    if (i > 0)
                        GUILayout.Box(GUIContent.none, divider);
                    DrawFound(mods[i]);
                }
                if (mods.Length == 0 && !mExploreBusy && mExploreError == null)
                    GUILayout.Label(T("explore.nothing"), muted);
                GUILayout.EndScrollView();

                if (mExplorePage > 1 || mExploreMore)
                {
                    GUILayout.BeginHorizontal();
                    GUILayout.FlexibleSpace();
                    GUI.enabled = mExplorePage > 1 && !mExploreBusy;
                    if (IconButton(Icon.Previous, "", page, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage - 1);
                    GUI.enabled = true;
                    // ‹ 1 … 4 5 [6] 7 8 … 12 ›, the installer's; without a page count, only the current page.
                    var last = Math.Max(mExplorePages, mExplorePage);
                    var shown = 0;
                    for (var n = mExplorePages > 0 ? 1 : mExplorePage; n <= last; n++)
                    {
                        if (n != 1 && n != last && Math.Abs(n - mExplorePage) > 2)
                            continue;
                        if (n > shown + 1 && shown > 0)
                            GUILayout.Label("…", inlineMuted, GUILayout.ExpandWidth(false));
                        if (GUILayout.Toggle(n == mExplorePage, n.ToString(), page, GUILayout.ExpandWidth(false)) && n != mExplorePage && !mExploreBusy)
                            Explore(n);
                        shown = n;
                    }
                    GUI.enabled = (mExploreMore || mExplorePage < last) && !mExploreBusy;
                    if (IconButton(Icon.Next, "", page, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage + 1);
                    GUI.enabled = true;
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                }
            }

            // A mod on a provider, laid out as the installer's Explore: name, version, author and tags over the summary,
            // the branches and the install button at the right.
#if IL2CPP
            [Il2CppInterop.Runtime.Attributes.HideFromIl2Cpp]
#endif
            void DrawFound(FoundMod mod)
            {
                GUILayout.BeginHorizontal(row);
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.BeginHorizontal();
                GUILayout.Label(mod.name, modName, GUILayout.ExpandWidth(false));
                GUILayout.Label(mod.version, inlineMuted, GUILayout.ExpandWidth(false));
                if (!string.IsNullOrEmpty(mod.author))
                    GUILayout.Label("· " + mod.author, inlineMuted, GUILayout.ExpandWidth(false));
                var source = Array.Find(mProviders, p => p.id == mod.provider);
                GUILayout.Label("from " + (source != null ? source.name : mod.provider), badge, GUILayout.ExpandWidth(false));
                if (!mod.compatible)
                    IconLabel(Icon.Error, T("explore.wrong_version"), tagDanger, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                var summary = !string.IsNullOrEmpty(mod.summary);
                if (summary)
                    GUILayout.Label(mod.summary, detail);
                GUILayout.EndVertical();

                // Beside the middle of the two lines. Not flexible space: that would stretch the rows of a short list
                // over the whole scroll view.
                GUILayout.BeginVertical(fit);
                if (summary)
                    GUILayout.Space(Scale(10));
                GUILayout.BeginHorizontal(fit);

                // Empty when it isn't installed.
                var slug = mod.slug ?? "";
                var installed = string.IsNullOrEmpty(mod.installed) ? null : mod.installed;
                mInstalls.TryGetValue(slug, out var asked);
                var working = slug.Length > 0 && mInstalls.ContainsKey(slug) && asked == null;

                // The branches of a mod that has more than one, the picked one lit.
                if (!mBranches.TryGetValue(slug, out var branch))
                    branch = mod.branch;
                var branches = mod.branches != null && mod.branches.Count > 1;
                if (branches && !working && asked != "" && !mod.queued)
                {
                    GUILayout.BeginHorizontal(segments, GUILayout.ExpandWidth(false));
                    foreach (var b in mod.branches)
                        if (GUILayout.Toggle(b.name == branch, b.name, segment, GUILayout.ExpandWidth(false)) && b.name != branch)
                            mBranches[slug] = branch = b.name;
                    GUILayout.EndHorizontal();
                }
                // The version shown is the default branch's, and branches number their own way: on another branch the mod
                // counts as installed, and its updates come from the update check.
                var isDefault = !branches || mod.branches.Exists(b => b.name == mod.branch && b.@default);
                var current = installed != null && branch == mod.branch && (installed == mod.version || !isDefault);
                if (working)
                    GUILayout.Label(T("working"), inlineMuted, GUILayout.ExpandWidth(false));
                else if (asked == "" || mod.queued)
                    IconLabel(Icon.Update, T("explore.next_start"), inlineAccent, GUILayout.ExpandWidth(false));
                else if (!string.IsNullOrEmpty(asked))
                    IconLabel(Icon.Error, T("explore.failed"), inlineDanger, GUILayout.ExpandWidth(false));
                else if (current)
                    IconLabel(Icon.Apply, T("installed"), inlineMuted, GUILayout.ExpandWidth(false));
                if (slug.Length > 0 && !working && asked != "" && !mod.queued && mod.compatible && !current
                    && IconButton(installed == null ? Icon.Install : Icon.Update, T(installed == null ? "install" : branch != mod.branch ? "branch.switch" : "update"), chipPrimary, GUILayout.ExpandWidth(false)))
                    Install(mod);
                GUILayout.EndHorizontal();
                GUILayout.EndVertical();
                GUILayout.EndHorizontal();
            }
        }
    }
}
