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
            static readonly string root = Path.GetDirectoryName(Path.GetDirectoryName(typeof(Installer).Assembly.Location));
            static readonly string program = Path.Combine(Path.Combine(Path.Combine(root, "NeoUMM"), "bin"), Path.DirectorySeparatorChar == '\\' ? "neoumm.exe" : "neoumm");
            static readonly Queue<Action> done = new Queue<Action>();

            public static bool Available => File.Exists(program);

            /// <summary>What the last start applied, for the log (the logger isn't up yet when it runs).</summary>
            public static string BootLog;

            // An argument as one word: without the characters that would end it. Callers put values after "--" or as
            // "--option=value", so one starting with '-' can't become a flag.
            public static string Word(string text) => "\"" + (text ?? "").Replace("\"", "").Replace("\\", "").Trim() + "\"";

            static int Run(string args, int timeout, out string output, out string error)
            {
                var info = new ProcessStartInfo(program, "--cli --game \"" + root + "\" " + args)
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
                    var read = new Thread(() => text = p.StandardOutput.ReadToEnd()) { IsBackground = true };
                    read.Start();
                    if (!p.WaitForExit(timeout))
                    {
                        try { p.Kill(); } catch (Exception) { }
                        output = "";
                        error = "timed out";
                        return -1;
                    }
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
            class FoundBranch
            {
                public string name;
                public bool @default;
            }

            class FoundMod
            {
                // branch: the one the installed mod follows, or the one an install takes when none is picked.
                public string provider, slug, name, version, summary, author, installed, branch;
                public bool verified, compatible, queued;
                public List<FoundBranch> branches;
            }

            class FoundPage
            {
                public List<FoundMod> mods;
                public bool more;
                public int pages;
                public List<string> errors;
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

            static readonly FoundMod[] noMods = new FoundMod[0];

            string mExploreQuery = "", mExploreError;
            FoundMod[] mExplore;
            int mExplorePage = 1, mExplorePages, mExploreRequest;
            bool mExploreMore, mExploreBusy;
            // Installs asked for in this run: slug to null (working), "" (queued) or the error.
            readonly Dictionary<string, string> mInstalls = new Dictionary<string, string>();
            // The branch picked for a mod in this run: slug to its name.
            readonly Dictionary<string, string> mBranches = new Dictionary<string, string>();

            // Updates the installer knows of (mods it installed), and whether a check or an install of them runs.
            FoundUpdate[] mUpdates = new FoundUpdate[0];
            bool mUpdatesBusy;

            void Explore(int page)
            {
                mExploreBusy = true;
                mExploreError = null;
                var request = ++mExploreRequest;
                Installer.Ask("--json search --page " + page + " -- " + Installer.Word(mExploreQuery), (ok, text) =>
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
                    if (found.errors != null && found.errors.Count > 0)
                        mExploreError = string.Join("\n", found.errors.ToArray());
                    mScrollPosition[tabId] = Vector2.zero;
                });
            }

            // From the branch picked for it, which it follows from then on; unpicked, the installer chooses.
            void Install(FoundMod mod)
            {
                mInstalls[mod.slug] = null;
                var branch = mBranches.TryGetValue(mod.slug, out var picked) ? " --branch=" + Installer.Word(picked) : "";
                Installer.Ask("install --provider=" + Installer.Word(mod.provider) + branch + " -- " + Installer.Word(mod.slug), (ok, text) =>
                {
                    mInstalls[mod.slug] = ok ? "" : text;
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
                    mUpdates = found.updates.ToArray();
                    foreach (var u in mUpdates)
                        Logger.Log(!string.IsNullOrEmpty(u.error) ? $"Update of {u.name} failed: {u.error}" : $"Update: {u.name} {u.from} -> {u.to}" + (u.queued ? " (installed at the next start)" : ""));
                });
            }

            // Above the mod list: what can be updated, or what the next start will install.
            void DrawUpdates()
            {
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
                if (IconButton(Icon.Search, T("explore.search"), chip, GUILayout.ExpandWidth(false)) || enter)
                    Explore(1);
                GUILayout.FlexibleSpace();
                if (mExploreBusy)
                    GUILayout.Label(T("loading"), inlineMuted, GUILayout.ExpandWidth(false));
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
                    if (IconButton(Icon.Previous, T("previous"), chip, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage - 1);
                    GUI.enabled = true;
                    GUILayout.Label(mExplorePages > 0 ? $"{mExplorePage} / {mExplorePages}" : mExplorePage.ToString(), inlineMuted, GUILayout.ExpandWidth(false));
                    GUI.enabled = mExploreMore && !mExploreBusy;
                    if (IconButton(Icon.Next, T("next"), chip, GUILayout.ExpandWidth(false)))
                        Explore(mExplorePage + 1);
                    GUI.enabled = true;
                    GUILayout.FlexibleSpace();
                    GUILayout.EndHorizontal();
                }
            }

            // A mod on a provider: the row of an installed mod, with its source and an install button in place of the switch.
            void DrawFound(FoundMod mod)
            {
                GUILayout.BeginHorizontal(row);
                GUILayout.BeginVertical(GUILayout.ExpandWidth(true));
                GUILayout.BeginHorizontal();
                GUILayout.Label(mod.name, modName, GUILayout.ExpandWidth(false));
                GUILayout.Label(mod.version, inlineMuted, GUILayout.ExpandWidth(false));
                GUILayout.Label(mod.provider, inlineMuted, GUILayout.ExpandWidth(false));
                if (!mod.verified)
                    IconLabel(Icon.Warning, T("source.unverified"), inlineWarn, GUILayout.ExpandWidth(false));
                GUILayout.EndHorizontal();
                var about = string.IsNullOrEmpty(mod.author) ? mod.summary : T("mods.by", "what", mod.summary, "author", mod.author);
                if (!string.IsNullOrEmpty(about))
                    GUILayout.Label(about, detail);
                GUILayout.EndVertical();

                // Empty when it isn't installed.
                var installed = string.IsNullOrEmpty(mod.installed) ? null : mod.installed;
                mInstalls.TryGetValue(mod.slug, out var asked);
                var working = mInstalls.ContainsKey(mod.slug) && asked == null;

                // The branches of a mod that has more than one, the picked one lit.
                if (!mBranches.TryGetValue(mod.slug, out var branch))
                    branch = mod.branch;
                var branches = mod.branches != null && mod.branches.Count > 1;
                if (branches && !working && asked != "" && !mod.queued)
                    foreach (var b in mod.branches)
                        if (GUILayout.Toggle(b.name == branch, b.name, chip, GUILayout.ExpandWidth(false)) && b.name != branch)
                            mBranches[mod.slug] = branch = b.name;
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
                else if (!mod.compatible)
                    IconLabel(Icon.Warning, T("explore.wrong_version"), inlineWarn, GUILayout.ExpandWidth(false));
                if (!working && asked != "" && !mod.queued && mod.compatible && !current
                    && IconButton(Icon.Install, T(installed == null ? "install" : branch != mod.branch ? "branch.switch" : "update"), chip, GUILayout.ExpandWidth(false)))
                    Install(mod);
                GUILayout.EndHorizontal();
            }
        }
    }
}
