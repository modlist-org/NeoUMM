using System;
using System.Configuration.Assemblies;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace UnityModManagerNet
{
    public static partial class Extensions
    {
        /// <summary>
        /// Only works on ARGB32, RGB24 and Alpha8 textures that are marked readable
        /// </summary>
        /// <param name="tex"></param>
        /// <param name="size"></param>
        public static void ResizeToIfLess(this Texture2D tex, int size)
        {
            float target = size;
            var t = Mathf.Max(tex.width / target, tex.height / target);
            if (t < 1f)
            {
                TextureScale.Bilinear(tex, (int)(tex.width / t), (int)(tex.height / t));
            }
        }
    }

    public static partial class Utils
    {
        /// <summary>
        /// [0.27.8]
        /// </summary>
        public static bool LoadImage(Texture2D tex, byte[] data)
        {
            try
            {
                if (UnityModManager.unityVersion.Major >= 2017)
                {
                    var assembly = Assembly.Load("UnityEngine.ImageConversionModule");
                    var imageConversion = assembly.GetType("UnityEngine.ImageConversion");
#if IL2CPP
                    var il2cppMethod = imageConversion?.GetMethod("LoadImage", new Type[] { typeof(Texture2D), typeof(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>) });
                    if (il2cppMethod != null)
                        return (bool)il2cppMethod.Invoke(null, new object[] { tex, (Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStructArray<byte>)data });
#endif
                    var LoadImage = imageConversion.GetMethod("LoadImage", new Type[] { typeof(Texture2D), typeof(byte[]) });
                    return (bool)LoadImage.Invoke(null, new object[] { tex, data });
                }
                else
                {
                    var LoadImage = typeof(Texture2D).GetMethod("LoadImage", new Type[] { typeof(byte[]) });
                    return (bool)LoadImage.Invoke(tex, new object[] { data });
                }
            }
            catch (Exception exception)
            {
                UnityModManager.Logger.NativeLog(exception.ToString());
                UnityModManager.Logger.Error("Error loading image");
                return false;
            }
        }

#if IL2CPP
        internal static Texture2D CreateTexture2D(int width, int height, TextureFormat format, bool mipChain, bool linear = false)
        {
            var t = typeof(Texture2D);
            var ctor = t.GetConstructor(new[] { typeof(int), typeof(int), typeof(TextureFormat), typeof(bool), typeof(bool) });
            if (ctor != null)
                return (Texture2D)ctor.Invoke(new object[] { width, height, format, mipChain, linear });
            ctor = t.GetConstructor(new[] { typeof(int), typeof(int), typeof(TextureFormat), typeof(bool) });
            if (ctor != null)
                return (Texture2D)ctor.Invoke(new object[] { width, height, format, mipChain });
            ctor = t.GetConstructor(new[] { typeof(int), typeof(int) });
            if (ctor != null)
                return (Texture2D)ctor.Invoke(new object[] { width, height });
            throw new MissingMethodException("UnityEngine.Texture2D constructor not found in interop assembly.");
        }
#endif

        /// <summary>
        /// [0.27.8] png|jpg
        /// </summary>
        public static Texture2D LoadTexture(string filepath)
        {
            try
            {
                if (filepath.EndsWith(".png", StringComparison.OrdinalIgnoreCase) || filepath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase))
                {
#if IL2CPP
                    var tex = CreateTexture2D(2, 2, TextureFormat.ARGB32, true, true);
#else
                    var tex = new Texture2D(2, 2, TextureFormat.ARGB32, true, true);
#endif
                    tex.name = Path.GetFileNameWithoutExtension(filepath);
                    if (LoadImage(tex, System.IO.File.ReadAllBytes(filepath)))
                        return tex;
                    UnityEngine.Object.Destroy(tex);
                }
                else
                {
                    UnityModManager.Logger.Log($"Unsupported file format for '{filepath}'.");
                }
            }
            catch (Exception exception)
            {
                UnityModManager.Logger.NativeLog(exception.ToString());
                UnityModManager.Logger.Error($"Error loading texture from '{filepath}'");
            }
            return null;
        }
    }

    public static class TextureScale
    {
        public class ThreadData
        {
            public int start;
            public int end;

            public ThreadData(int s, int e)
            {
                start = s;
                end = e;
            }
        }

        private static Color[] texColors;
        private static Color[] newColors;
        private static int w;
        private static float ratioX;
        private static float ratioY;
        private static int w2;
        private static int finishCount;
        private static Mutex mutex;

        public static void Point(Texture2D tex, int newWidth, int newHeight)
        {
            ThreadedScale(tex, newWidth, newHeight, false);
        }

        public static void Bilinear(Texture2D tex, int newWidth, int newHeight)
        {
            ThreadedScale(tex, newWidth, newHeight, true);
        }

        private static void ThreadedScale(Texture2D tex, int newWidth, int newHeight, bool useBilinear)
        {
#if IL2CPP
            texColors = tex.GetPixels().ToArray();
#else
            texColors = tex.GetPixels();
#endif
            newColors = new Color[newWidth * newHeight];
            if (useBilinear && (tex.width <= 1 || tex.height <= 1))
                useBilinear = false;
            if (useBilinear)
            {
                ratioX = 1.0f / ((float)newWidth / (tex.width - 1));
                ratioY = 1.0f / ((float)newHeight / (tex.height - 1));
            }
            else
            {
                ratioX = ((float)tex.width) / newWidth;
                ratioY = ((float)tex.height) / newHeight;
            }
            w = tex.width;
            w2 = newWidth;
            var cores = Mathf.Min(SystemInfo.processorCount, newHeight);
            var slice = newHeight / cores;

            finishCount = 0;
            if (mutex == null)
            {
                mutex = new Mutex(false);
            }
            if (cores > 1)
            {
                int i = 0;
                ThreadData threadData;
                for (i = 0; i < cores - 1; i++)
                {
                    threadData = new ThreadData(slice * i, slice * (i + 1));
                    ParameterizedThreadStart ts =
                        useBilinear ? new ParameterizedThreadStart(BilinearScale) : new ParameterizedThreadStart(PointScale);
                    Thread thread = new Thread(ts);
                    thread.Start(threadData);
                }
                threadData = new ThreadData(slice * i, newHeight);
                if (useBilinear)
                {
                    BilinearScale(threadData);
                }
                else
                {
                    PointScale(threadData);
                }
                while (finishCount < cores)
                {
                    Thread.Sleep(1);
                }
            }
            else
            {
                ThreadData threadData = new ThreadData(0, newHeight);
                if (useBilinear)
                {
                    BilinearScale(threadData);
                }
                else
                {
                    PointScale(threadData);
                }
            }

            var reinit = typeof(Texture2D).GetMethod("Reinitialize", new[] { typeof(int), typeof(int) })
                ?? typeof(Texture2D).GetMethod("Resize", new[] { typeof(int), typeof(int) });
            reinit?.Invoke(tex, new object[] { newWidth, newHeight });
            tex.SetPixels(newColors);
            tex.Apply();

            texColors = null;
            newColors = null;
        }

        public static void BilinearScale(System.Object obj)
        {
            try
            {
                ThreadData threadData = (ThreadData)obj;
                for (var y = threadData.start; y < threadData.end; y++)
                {
                    int yFloor = (int)Mathf.Floor(y * ratioY);
                    var y1 = yFloor * w;
                    var y2 = (yFloor + 1) * w;
                    var yw = y * w2;

                    for (var x = 0; x < w2; x++)
                    {
                        int xFloor = (int)Mathf.Floor(x * ratioX);
                        var xLerp = x * ratioX - xFloor;
                        newColors[yw + x] = ColorLerpUnclamped(ColorLerpUnclamped(texColors[y1 + xFloor], texColors[y1 + xFloor + 1], xLerp),
                            ColorLerpUnclamped(texColors[y2 + xFloor], texColors[y2 + xFloor + 1], xLerp), y * ratioY - yFloor);
                    }
                }
            }
            finally
            {
                mutex.WaitOne();
                finishCount++;
                mutex.ReleaseMutex();
            }
        }

        public static void PointScale(System.Object obj)
        {
            try
            {
                ThreadData threadData = (ThreadData)obj;
                for (var y = threadData.start; y < threadData.end; y++)
                {
                    var thisY = (int)(ratioY * y) * w;
                    var yw = y * w2;
                    for (var x = 0; x < w2; x++)
                    {
                        newColors[yw + x] = texColors[(int)(thisY + ratioX * x)];
                    }
                }
            }
            finally
            {
                mutex.WaitOne();
                finishCount++;
                mutex.ReleaseMutex();
            }
        }

        private static Color ColorLerpUnclamped(Color c1, Color c2, float value)
        {
            return new Color(c1.r + (c2.r - c1.r) * value, c1.g + (c2.g - c1.g) * value, c1.b + (c2.b - c1.b) * value, c1.a + (c2.a - c1.a) * value);
        }
    }
}