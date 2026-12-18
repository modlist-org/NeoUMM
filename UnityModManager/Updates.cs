using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.Events;
#if IL2CPP
using System.Net.Http;
using System.Threading.Tasks;
#else
using UnityEngine.Networking;
#endif
using static UnityModManagerNet.UnityModManager;

namespace UnityModManagerNet
{
    public partial class UnityModManager
    {
        public class NexusModInfo
        {
            public string name;
            public int mod_id;
            public string domain_name;
            public string version;
        }

        private static void CheckModUpdates()
        {
            // No ping to 8.8.8.8 first: it held the main thread up to 2 s, on every launch where ICMP is blocked. The downloads
            // run in the background and fail on their own when offline; a check counts once one of them succeeds.
            Logger.Log("Checking updates.");

            var urls = new HashSet<string>();
            var nexusUrls = new HashSet<string>();

            foreach (var modEntry in modEntries)
            {
                if (!string.IsNullOrEmpty(modEntry.Info.Repository))
                {
                    urls.Add(modEntry.Info.Repository);
                }

                if (!string.IsNullOrEmpty(modEntry.Info.HomePage) && ParseNexusUrl(modEntry.Info.HomePage, out string nexusGame, out string nexusModId))
                {
                    nexusUrls.Add(modEntry.Info.HomePage);
                }
            }

            if (urls.Count > 0)
            {
                foreach (var url in urls)
                {
#if IL2CPP
                    DownloadStringAsync(url, ParseRepository);
#else
                    if (unityVersion < new Version(5, 4))
                    {
                        UI.Instance.StartCoroutine(DownloadString_5_3(url, ParseRepository));
                    }
                    else
                    {
                        UI.Instance.StartCoroutine(DownloadString(url, ParseRepository));
                    }
#endif
                }
            }

            if (nexusUrls.Count > 0)
            {
                foreach (var url in nexusUrls)
                {
#if IL2CPP
                    DownloadStringAsync(url, ParseNexus);
#else
                    if (unityVersion >= new Version(5, 4))
                    {
                        UI.Instance.StartCoroutine(DownloadString(url, ParseNexus));
                    }
#endif
                }
            }
        }

        private static void ParseRepository(string json, string url)
        {
            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            try
            {
                var repository = TinyJson.JSONParser.FromJson<Repository>(json);
                if (repository != null && repository.Releases != null && repository.Releases.Length > 0)
                {
                    foreach (var release in repository.Releases)
                    {
                        if (!string.IsNullOrEmpty(release.Id) && !string.IsNullOrEmpty(release.Version))
                        {
                            var modEntry = FindMod(release.Id);
                            if (modEntry != null)
                            {
                                var ver = ParseVersion(release.Version);
                                if (modEntry.Version < ver && (modEntry.NewestVersion == null || modEntry.NewestVersion < ver))
                                {
                                    modEntry.NewestVersion = ver;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log(string.Format("Error checking mod updates on '{0}'.", url));
                Logger.Log(e.Message);
            }
        }

        private static void ParseNexus(string json, string url)
        {
            if (string.IsNullOrEmpty(json))
            {
                return;
            }

            try
            {
                var result = TinyJson.JSONParser.FromJson<NexusModInfo>(json);
                if (result != null && !string.IsNullOrEmpty(result.version))
                {
                    var mod = modEntries.Find((x) => x.Info.HomePage == url);
                    if (mod != null)
                    {
                        var ver = ParseVersion(result.version);
                        if (mod.Version < ver && (mod.NewestVersion == null || mod.NewestVersion < ver))
                        {
                            mod.NewestVersion = ver;
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Logger.Log(string.Format("Error checking mod updates on '{0}'.", url));
                Logger.Log(e.Message);
            }
        }

        public static bool HasNetworkConnection()
        {
#if IL2CPP
            try
            {
                using var ping = new System.Net.NetworkInformation.Ping();
                return ping.Send("8.8.8.8", 2000).Status == IPStatus.Success;
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
                return false;
            }
#else
            try
            {
                var timeout = 2000;
                var ping = new UnityEngine.Ping("8.8.8.8");
                while (!ping.isDone)
                {
                    Thread.Sleep(10);
                    timeout -= 10;
                    if (timeout <= 0)
                    {
                        return false;
                    }
                }
                return true;
            }
            catch (Exception e)
            {
                Console.WriteLine(e.Message);
            }

            return false;
#endif
        }

        private static bool nexusApiSupportLogged;

#if IL2CPP
        private static readonly HttpClient httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly System.Collections.Concurrent.ConcurrentQueue<Action> updateResponses = new System.Collections.Concurrent.ConcurrentQueue<Action>();

        private static void DownloadStringAsync(string url, Action<string, string> handler)
        {
            var orgUrl = url;
            var nexus = ParseNexusUrl(url, out string nexusGame, out string nexusModId);
            if (nexus)
            {
                if (string.IsNullOrEmpty(InstallerParams.APIkey))
                {
                    if (!nexusApiSupportLogged)
                    {
                        nexusApiSupportLogged = true;
                        Logger.Log($"The nexus api key is missing. Without it, you won't be able to check for updates. You can configure it via the UnityModManager Installer. If you don't need it, just ignore.");
                    }
                    return;
                }
                url = $"https://api.nexusmods.com/v1/games/{nexusGame}/mods/{nexusModId}.json";
            }

            Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, url);
                    req.Headers.TryAddWithoutValidation("User-Agent", $"NeoUMM/{version}");
                    if (nexus)
                    {
                        req.Headers.TryAddWithoutValidation("apikey", InstallerParams.APIkey);
                        req.Headers.TryAddWithoutValidation("Application-Version", version.ToString());
                        req.Headers.TryAddWithoutValidation("Application-Name", "UnityModManager");
                    }
                    using var resp = await httpClient.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        Logger.Log($"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}");
                        Logger.Log(string.Format("Error downloading '{0}'.", url));
                        return;
                    }
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    updateResponses.Enqueue(() =>
                    {
                        Params.LastUpdateCheck = DateTime.Now;
                        handler(body, orgUrl);
                    });
                }
                catch (Exception e)
                {
                    Logger.Log(e.Message);
                    Logger.Log(string.Format("Error downloading '{0}'.", url));
                }
            });
        }
#else
        private static IEnumerator DownloadString(string url, UnityAction<string, string> handler)
        {
            var orgUrl = url;
            var nexus = ParseNexusUrl(url, out string nexusGame, out string nexusModId);
            if (nexus)
            {
                if (string.IsNullOrEmpty(InstallerParams.APIkey))
                {
                    if (!nexusApiSupportLogged)
                    {
                        nexusApiSupportLogged = true;
                        Logger.Log($"The nexus api key is missing. Without it, you won't be able to check for updates. You can configure it via the UnityModManager Installer. If you don't need it, just ignore.");
                    }
                    yield break;
                }
                url = $"https://api.nexusmods.com/v1/games/{nexusGame}/mods/{nexusModId}.json";
            }
            using (var www = UnityWebRequest.Get(url))
            {
                try { www.SetRequestHeader("User-Agent", $"NeoUMM/{version}"); } catch { }
                if (nexus)
                {
                    www.SetRequestHeader("Content-Type", "application/json");
                    www.SetRequestHeader("apikey", InstallerParams.APIkey);
                    www.SetRequestHeader("Application-Version", version.ToString());
                    www.SetRequestHeader("Application-Name", "UnityModManager");
                }
                var send = typeof(UnityWebRequest).GetMethod("SendWebRequest", Type.EmptyTypes)
                    ?? typeof(UnityWebRequest).GetMethod("Send", Type.EmptyTypes);
                if (send == null)
                {
                    Logger.Log("UnityWebRequest.SendWebRequest/Send not found.");
                    yield break;
                }
                yield return send.Invoke(www, null);

                bool failed;
                var getResult = typeof(UnityWebRequest).GetMethod("get_result");
                if (getResult != null)
                {
                    // Unity 2020.2+: UnityWebRequest.Result.Success == 1.
                    failed = Convert.ToInt32(getResult.Invoke(www, null)) != 1;
                }
                else
                {
                    var isError = unityVersion.Major >= 2017
                        ? typeof(UnityWebRequest).GetMethod("get_isNetworkError")
                        : typeof(UnityWebRequest).GetMethod("get_isError");
                    var isHttpError = unityVersion.Major >= 2017
                        ? typeof(UnityWebRequest).GetMethod("get_isHttpError")
                        : null;
                    failed = isError == null
                        || (bool)isError.Invoke(www, null)
                        || (isHttpError != null && (bool)isHttpError.Invoke(www, null));
                }

                if (failed)
                {
                    Logger.Log(www.error);
                    Logger.Log(string.Format("Error downloading '{0}'.", url));
                    yield break;
                }
                Params.LastUpdateCheck = DateTime.Now;
                handler(www.downloadHandler.text, orgUrl);
            }
        }

        private static IEnumerator DownloadString_5_3(string url, UnityAction<string, string> handler)
        {
            var www = new WWW(url, null, new Dictionary<string, string> { { "User-Agent", $"NeoUMM/{version}" } });
            yield return www;

            if (!string.IsNullOrEmpty(www.error))
            {
                Logger.Log(www.error);
                Logger.Log(string.Format("Error downloading '{0}'.", url));
                yield break;
            }
            Params.LastUpdateCheck = DateTime.Now;
            handler(www.text, url);
        }
#endif
    }
}
