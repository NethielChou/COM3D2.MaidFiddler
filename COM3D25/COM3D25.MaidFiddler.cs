// COM3D25.MaidFiddler.cs
// COM3D2.5 (Unity 2022 / engine 3.49.6) adaptation of Maid Fiddler Core.
// Based on COM3D2.MaidFiddler (https://github.com/ghorsington/COM3D2.MaidFiddler)
// Copyright (c) 2018 Geoffrey Horsington, licensed under the MIT License (see LICENSE).
// Modifications for COM3D2.5 by NethielChou, 2026.
using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using BepInEx;
using BepInEx.Logging;
using COM3D2.MaidFiddler.Core.Hooks;
using COM3D2.MaidFiddler.Core.IPC;
using COM3D2.MaidFiddler.Core.IPC.Util;
using COM3D2.MaidFiddler.Core.Service;
using COM3D2.MaidFiddler.Core.Utils;
using GhettoPipes;
using HarmonyLib;
using MaidStatus;
using MaidStatus.CsvData;
using MsgPack;
using MsgPack.Serialization;
using PlayerStatus;
using Schedule;
using UnityEngine;
using Yotogis;

[assembly: AssemblyTitle("COM3D2.MaidFiddler.Plugin")]
[assembly: AssemblyProduct("COM3D2.MaidFiddler.Plugin")]
[assembly: AssemblyVersion("1.0.8.2")]
[assembly: AssemblyFileVersion("1.0.8.2")]

namespace GhettoPipes
{
    public class NamedPipeStream : Stream
    {
        [Flags]
        public enum PipeDirection
        {
            In = 1,
            Out = 2,
            InOut = 3
        }

        public enum PipeReadMode
        {
            Byte = 0,
            Message = 2
        }

        public enum PipeType
        {
            Client,
            Server
        }

        public enum PipeWriteMode
        {
            Byte = 0,
            Message = 4
        }

        private static class Win32Api
        {
            public struct SecurityAttributes
            {
                public int Length;
                public IntPtr SecurityDescriptor;
                public bool Inheritable;
            }

            public const uint GENERIC_READ = 2147483648u;
            public const uint GENERIC_WRITE = 1073741824u;
            public const uint OPEN_EXISTING = 3u;
            public const uint PIPE_WAIT = 0u;
            public const uint PIPE_UNLIMITED_INSTANCES = 255u;
            public const uint NMPWAIT_WAIT_FOREVER = uint.MaxValue;
            public const int ERROR_PIPE_CONNECTED = 535;
            private const int SDDL_REVISION_1 = 1;

            public static readonly IntPtr INVALID_HANDLE_VALUE = new IntPtr(-1);

            public static readonly SecurityAttributes NullAttributes = new SecurityAttributes
            {
                Inheritable = true,
                Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                SecurityDescriptor = IntPtr.Zero
            };

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool CloseHandle(IntPtr handle);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool ConnectNamedPipe(IntPtr hHandle, IntPtr lpOverlapped);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr CreateFile(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern IntPtr CreateNamedPipe(string lpName, uint dwOpenMode, uint dwPipeMode, uint nMaxInstances, uint nOutBufferSize, uint nInBufferSize, uint nDefaultTimeOut, ref SecurityAttributes pipeSecurityDescriptor);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool DisconnectNamedPipe(IntPtr hHandle);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool FlushFileBuffers(IntPtr handle);

            public static SecurityAttributes GetSecurityAttributesFromSDDL(string sddl)
            {
                SecurityAttributes result = new SecurityAttributes
                {
                    Length = Marshal.SizeOf(typeof(SecurityAttributes)),
                    Inheritable = true,
                    SecurityDescriptor = IntPtr.Zero
                };
                ConvertStringSecurityDescriptorToSecurityDescriptor(sddl, SDDL_REVISION_1, out result.SecurityDescriptor, IntPtr.Zero);
                return result;
            }

            [DllImport("kernel32.dll")]
            public static extern IntPtr LocalFree(IntPtr hMem);

            [DllImport("kernel32.dll", SetLastError = true)]
            public static extern bool PeekNamedPipe(IntPtr handle, byte[] buffer, int nBufferSize, out int bytesRead, out int bytesAvail, out int bytesLeft);

            [DllImport("kernel32.dll", SetLastError = true)]
            public unsafe static extern bool ReadFile(IntPtr handle, byte* buffer, int toRead, out int read, IntPtr zero);

            [DllImport("kernel32.dll", SetLastError = true)]
            public unsafe static extern bool WriteFile(IntPtr handle, byte* buffer, int count, out int written, IntPtr zero);

            [DllImport("Advapi32.dll", BestFitMapping = false, CharSet = CharSet.Auto, SetLastError = true)]
            private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptor(string stringSecurityDescriptor, int stringSdRevision, out IntPtr pSecurityDescriptor, IntPtr securityDescriptorSize);
        }

        private readonly PipeType pipeType;
        private PipeDirection direction;
        private IntPtr handle;

        private const int ERROR_BROKEN_PIPE = 109;
        private const int ERROR_SUCCESS = 0;

        public override bool CanRead { get { return (direction & PipeDirection.In) != 0; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return (direction & PipeDirection.Out) != 0; } }

        public bool DataAvailable
        {
            get
            {
                int r, avail, left;
                if (Win32Api.PeekNamedPipe(handle, null, 0, out r, out avail, out left))
                    return avail > 0;
                return false;
            }
        }

        public bool IsConnected
        {
            get
            {
                if (pipeType != PipeType.Server)
                    throw new Exception("IsConnected() is only for server-side streams");
                if (Win32Api.ConnectNamedPipe(handle, IntPtr.Zero))
                    return false;
                return Marshal.GetLastWin32Error() == Win32Api.ERROR_PIPE_CONNECTED;
            }
        }

        public override long Length { get { throw new NotSupportedException("NamedPipeStream does not support seeking"); } }

        public override long Position
        {
            get { throw new NotSupportedException("NamedPipeStream does not support seeking"); }
            set { throw new NotSupportedException("NamedPipeStream does not support seeking"); }
        }

        protected NamedPipeStream(PipeType type)
        {
            handle = IntPtr.Zero;
            pipeType = type;
        }

        public override void Close()
        {
            if (handle != IntPtr.Zero && handle != Win32Api.INVALID_HANDLE_VALUE)
            {
                Win32Api.CloseHandle(handle);
            }
            handle = IntPtr.Zero;
        }

        public static NamedPipeStream Create(string pipeName, PipeDirection pipeDirection, PipeWriteMode writeMode, PipeReadMode readMode, string securityDescriptor)
        {
            Win32Api.SecurityAttributes sa = (securityDescriptor != null)
                ? Win32Api.GetSecurityAttributesFromSDDL(securityDescriptor)
                : Win32Api.NullAttributes;

            IntPtr h = Win32Api.CreateNamedPipe(
                "\\\\.\\pipe\\" + pipeName,
                (uint)pipeDirection,
                (uint)writeMode | (uint)readMode | Win32Api.PIPE_WAIT,
                Win32Api.PIPE_UNLIMITED_INSTANCES,
                0u,
                1024u,
                Win32Api.NMPWAIT_WAIT_FOREVER,
                ref sa);

            if (sa.SecurityDescriptor != IntPtr.Zero)
            {
                Win32Api.LocalFree(sa.SecurityDescriptor);
            }
            if (h == Win32Api.INVALID_HANDLE_VALUE || h == IntPtr.Zero)
            {
                ThrowWin32Error("Error creating named pipe " + pipeName + ".");
            }
            return new NamedPipeStream(PipeType.Server)
            {
                handle = h,
                direction = pipeDirection
            };
        }

        public void Disconnect()
        {
            if (pipeType != PipeType.Server)
                throw new NotSupportedException("Disconnect() is only for server-side streams");
            if (handle != IntPtr.Zero)
                Win32Api.DisconnectNamedPipe(handle);
        }

        public override void Flush()
        {
            if (!CanWrite)
                throw new NotSupportedException("The pipe must be allowed to write to flush");
            if (handle == IntPtr.Zero)
                throw new ObjectDisposedException("NamedPipeStream", "The stream has already been closed");
            Win32Api.FlushFileBuffers(handle);
        }

        public unsafe override int Read(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (buffer.Length < offset + count) throw new ArgumentException("Buffer is not large enough", "buffer");
            if (offset < 0) throw new ArgumentOutOfRangeException("offset");
            if (count < 0) throw new ArgumentOutOfRangeException("count");
            if (!CanRead) throw new NotSupportedException("Stream does not support reading");
            if (handle == IntPtr.Zero) throw new ObjectDisposedException("NamedPipeStream");

            if (count == 0) return 0;

            fixed (byte* ptr = buffer)
            {
                int read;
                if (!Win32Api.ReadFile(handle, ptr + offset, count, out read, IntPtr.Zero))
                {
                    ThrowWin32Error("ReadFile failed");
                }
                if (read == 0)
                {
                    throw new EndOfStreamException("The pipe has been ended");
                }
                return read;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long length)
        {
            throw new NotSupportedException();
        }

        public bool WaitForConnection()
        {
            if (pipeType != PipeType.Server)
                throw new Exception("WaitForConnection() is only for server-side streams");
            Win32Api.DisconnectNamedPipe(handle);
            if (Win32Api.ConnectNamedPipe(handle, IntPtr.Zero))
                return true;
            return Marshal.GetLastWin32Error() == Win32Api.ERROR_PIPE_CONNECTED;
        }

        public unsafe override void Write(byte[] buffer, int offset, int count)
        {
            if (buffer == null) throw new ArgumentNullException("buffer");
            if (buffer.Length < offset + count) throw new ArgumentException("Buffer does not contain requested data", "buffer");
            if (offset < 0) throw new ArgumentOutOfRangeException("offset");
            if (count < 0) throw new ArgumentOutOfRangeException("count");
            if (!CanWrite) throw new NotSupportedException("Stream does not support writing");
            if (handle == IntPtr.Zero) throw new ObjectDisposedException("NamedPipeStream");

            if (count == 0) return;

            fixed (byte* ptr = buffer)
            {
                int written;
                if (!Win32Api.WriteFile(handle, ptr + offset, count, out written, IntPtr.Zero))
                {
                    ThrowWin32Error("Writing to the stream failed");
                }
                if (written < count)
                {
                    throw new IOException("Failed to write entire buffer to pipe");
                }
            }
        }

        private static void ThrowWin32Error(string message)
        {
            int err = Marshal.GetLastWin32Error();
            if (err == ERROR_SUCCESS) return;
            if (err == ERROR_BROKEN_PIPE)
                throw new EndOfStreamException("The pipe has been ended");
            throw new Win32Exception(err, message + " (Win32 error " + err + ")");
        }
    }
}

namespace COM3D2.MaidFiddler.Core
{
    [BepInPlugin("org.denikson.com3d2.maidfiddler", "Maid Fiddler (COM3D2.5)", "1.0.8.2")]
    public class MaidFiddlerPlugin : BaseUnityPlugin
    {
        private PipeService<COM3D2.MaidFiddler.Core.Service.Service> pipeServer;
        private COM3D2.MaidFiddler.Core.Service.Service service;
        private Harmony harmony;

        internal string Version
        {
            get { return typeof(MaidFiddlerPlugin).Assembly.GetName().Version.ToString(); }
        }

        private void Awake()
        {
            COM3D2.MaidFiddler.Core.Utils.Debugger.LogSource = Logger;
            UnityEngine.Object.DontDestroyOnLoad(this);
            Application.runInBackground = true;

            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Starting up Maid Fiddler (COM3D2.5) " + Version);

            try
            {
                harmony = new Harmony("org.denikson.com3d2.maidfiddler");
                HarmonyPatchInstaller.InstallAll(harmony);
            }
            catch (Exception ex)
            {
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Error, "Harmony install error: " + ex);
            }

            service = new COM3D2.MaidFiddler.Core.Service.Service(this);
            service.eventServer.ConnectionLost += OnConnectionLost;

            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Starting pipe server MaidFiddlerService...");
            pipeServer = new PipeService<COM3D2.MaidFiddler.Core.Service.Service>(service, "MaidFiddlerService");
            pipeServer.ConnectionLost += OnConnectionLost;
            pipeServer.Run();
            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Started pipe server MaidFiddlerService + MaidFildderEventEmitter!");
        }

        private void LateUpdate()
        {
            if (service != null)
            {
                service.UpdateActiveMaidStatus();
            }
        }

        private void OnDestroy()
        {
            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Stopping MaidFiddler");
            try
            {
                if (pipeServer != null) pipeServer.Dispose();
            }
            catch (Exception) { }
            try
            {
                if (harmony != null) harmony.UnpatchSelf();
            }
            catch (Exception) { }
            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Maid Fiddler stopped!");
        }

        private void OnConnectionLost(object sender, EventArgs e)
        {
            try
            {
                if (service.eventServer != null)
                {
                    service.eventServer.ResetAndWait();
                }
            }
            catch (Exception) { }
        }
    }
}

namespace COM3D2.MaidFiddler.Core.Utils
{
    public struct LogLevel
    {
        public static LogLevel Info = new LogLevel("INFO", ConsoleColor.DarkCyan);
        public static LogLevel Warning = new LogLevel("WARNING", ConsoleColor.Yellow);
        public static LogLevel Error = new LogLevel("ERROR", ConsoleColor.Red);

        public ConsoleColor Color { get; private set; }
        public string Tag { get; private set; }

        public LogLevel(string tag, ConsoleColor col)
            : this()
        {
            Tag = tag;
            Color = col;
        }
    }

    public static class Debugger
    {
        public static ManualLogSource LogSource;

        public static void WriteLine(string s)
        {
            if (LogSource != null) LogSource.LogInfo(s);
        }

        public static void WriteLine(LogLevel level, string s)
        {
            if (LogSource == null) return;
            if (level.Tag == "ERROR") LogSource.LogError(s);
            else if (level.Tag == "WARNING") LogSource.LogWarning(s);
            else LogSource.LogInfo(s);
        }
    }

    public static class ImageUtils
    {
        public static byte[] SafeEncodeToPNG(Texture2D tex)
        {
            if (tex == null) return null;
            try
            {
                if (tex.isReadable)
                {
                    byte[] direct = ImageConversion.EncodeToPNG(tex);
                    if (direct != null && direct.Length > 0)
                        return direct;
                }
            }
            catch (Exception) { }

            RenderTexture rt = null;
            RenderTexture prev = RenderTexture.active;
            Texture2D copy = null;
            try
            {
                int w = Math.Max(1, tex.width);
                int h = Math.Max(1, tex.height);
                rt = RenderTexture.GetTemporary(w, h, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                copy = new Texture2D(w, h, TextureFormat.RGBA32, false);
                copy.ReadPixels(new Rect(0, 0, w, h), 0, 0);
                copy.Apply(false);
                return ImageConversion.EncodeToPNG(copy);
            }
            catch (Exception ex)
            {
                Debugger.WriteLine(LogLevel.Warning, "SafeEncodeToPNG failed: " + ex.Message);
                return null;
            }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (copy != null) UnityEngine.Object.Destroy(copy);
            }
        }
    }

    public class ExecutorHelper : MonoBehaviour
    {
        private readonly List<Action> actions = new List<Action>();
        private int mainThreadId;

        private void Awake()
        {
            mainThreadId = Thread.CurrentThread.ManagedThreadId;
            UnityEngine.Object.DontDestroyOnLoad(this);
        }

        private void Update()
        {
            List<Action> batch;
            lock (actions)
            {
                if (actions.Count == 0) return;
                batch = new List<Action>(actions);
                actions.Clear();
            }
            for (int i = 0; i < batch.Count; i++)
            {
                batch[i]();
            }
        }

        public void RunSync(Action action)
        {
            if (Thread.CurrentThread.ManagedThreadId == mainThreadId)
            {
                action();
                return;
            }

            ManualResetEvent mre = new ManualResetEvent(false);
            Exception ex = null;
            lock (actions)
            {
                actions.Add(delegate
                {
                    try
                    {
                        action();
                    }
                    catch (Exception e)
                    {
                        ex = e;
                    }
                    finally
                    {
                        mre.Set();
                    }
                });
            }

            if (!mre.WaitOne(15000))
            {
                throw new TimeoutException("Timed out waiting for Unity main thread.");
            }
            if (ex != null)
            {
                throw ex;
            }
        }
    }

    public static class Extensions
    {
        private static readonly HashSet<Type> NativeFileTypes = new HashSet<Type>
        {
            typeof(sbyte), typeof(short), typeof(int), typeof(long),
            typeof(byte), typeof(ushort), typeof(uint), typeof(ulong),
            typeof(float), typeof(double), typeof(decimal), typeof(bool)
        };

        public static bool IsNativeType(this Type self)
        {
            return NativeFileTypes.Contains(self) || NativeFileTypes.Contains(Nullable.GetUnderlyingType(self));
        }
    }

    public interface IWatcher<in T>
    {
        Action<string, object> OnValueChanged { get; set; }
        void Set(T instance);
        void Update(T instance);
    }

    // Replaces DefineDynamicAssembly(RunAndSave) with a clean reflection-based watcher
    public class ReflectionFieldWatcher<T> : IWatcher<T>
    {
        private readonly FieldInfo[] fields;
        private readonly object[] snapshots;
        private bool initialized;

        public Action<string, object> OnValueChanged { get; set; }

        public ReflectionFieldWatcher()
        {
            fields = typeof(T).GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(delegate(FieldInfo f) { return f.FieldType.IsValueType || f.FieldType.IsEnum || f.FieldType == typeof(string); })
                .ToArray();
            snapshots = new object[fields.Length];
        }

        public void Set(T instance)
        {
            if (instance == null)
            {
                initialized = false;
                return;
            }
            for (int i = 0; i < fields.Length; i++)
            {
                snapshots[i] = fields[i].GetValue(instance);
            }
            initialized = true;
        }

        public void Update(T instance)
        {
            if (!initialized || instance == null) return;
            Action<string, object> cb = OnValueChanged;
            for (int i = 0; i < fields.Length; i++)
            {
                object cur = fields[i].GetValue(instance);
                if (!object.Equals(cur, snapshots[i]))
                {
                    snapshots[i] = cur;
                    if (cb != null)
                    {
                        cb(fields[i].Name, cur);
                    }
                }
            }
        }
    }

    public static class FieldWatcher
    {
        public static IWatcher<T> CreateWatcher<T>()
        {
            return new ReflectionFieldWatcher<T>();
        }
    }
}

namespace COM3D2.MaidFiddler.Core.Service
{
    public class Service : IDisposable
    {
        private static readonly HashSet<string> maxBlacklist = new HashSet<string>(StringComparer.InvariantCultureIgnoreCase) { "employmentDay", "popularRank" };

        public PipeEventEmitter eventServer;
        private readonly Dictionary<string, Dictionary<string, bool>> maidLockList = new Dictionary<string, Dictionary<string, bool>>();

        private Maid selectedMaid;
        private string selectedMaidGuid;

        private Dictionary<string, MethodInfo> playerGetters;
        private Dictionary<string, MethodInfo> playerSetters;
        private Dictionary<string, bool> playerStatusLocks;

        private readonly MonoBehaviour parent;
        internal readonly ExecutorHelper exec;
        private readonly GameObject go;

        private Dictionary<string, MethodInfo> maidGetters;
        private Dictionary<string, MethodInfo> maidSetters;
        private Dictionary<string, FieldInfo> maidFields;

        private FieldInfo bonusStatusField;
        private FieldInfo[] bonusStatusFields;
        private IWatcher<MaidStatus.Status> maidStatusWatcher;

        private bool EmitEvents { get; set; }
        private bool IsDeserializing { get; set; }
        private bool GloballyUnlocked { get; set; }

        public int GameVersion
        {
            get { return (int)typeof(Misc).GetField("GAME_VERSION").GetValue(null); }
        }

        public string Version
        {
            get { return typeof(Service).Assembly.GetName().Version.ToString(); }
        }

        public Service(MonoBehaviour parent)
        {
            EmitEvents = true;
            this.parent = parent;
            go = new GameObject("MaidFiddlerExecutor");
            UnityEngine.Object.DontDestroyOnLoad(go);
            exec = go.AddComponent<ExecutorHelper>();

            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Created MaidFiddler service provider!");
            InitPlayerStatus();
            InitMaidMgr();
            InitMaidStatus();
            InitGameMain();
            InitEventEmitter();

            MiscHooks.DummySkillTreeCreationStart += delegate { EmitEvents = false; };
            MiscHooks.DummySkillTreeCreationEnd += delegate { EmitEvents = true; };
        }

        public void Dispose()
        {
            if (eventServer != null) eventServer.Dispose();
        }

        public bool ToggleAllParametersLockActive(bool toggle)
        {
            if (selectedMaid == null) return false;
            Dictionary<string, bool> locks = GetLocks(selectedMaidGuid);
            string[] keys = locks.Keys.ToArray();
            for (int i = 0; i < keys.Length; i++) locks[keys[i]] = toggle;
            return true;
        }

        public bool MaxAllActive()
        {
            if (selectedMaid == null) return false;
            EmitEvents = false;
            MaxAll(selectedMaid);
            EmitEvents = true;
            return true;
        }

        public bool FixYotogiSkillsActive()
        {
            if (selectedMaid == null || MiscHooks.EnableYotogiSkills) return false;
            EmitEvents = false;
            FixYotogiSkills(selectedMaid);
            EmitEvents = true;
            return true;
        }

        public bool FixYotogiSkillsAll()
        {
            if (MiscHooks.EnableYotogiSkills) return false;
            EmitEvents = false;
            foreach (Maid stockMaid in GameMain.Instance.CharacterMgr.GetStockMaidList()) FixYotogiSkills(stockMaid);
            EmitEvents = true;
            return true;
        }

        public bool MaxAllForAllMaids()
        {
            EmitEvents = false;
            foreach (Maid stockMaid in GameMain.Instance.CharacterMgr.GetStockMaidList()) MaxAll(stockMaid);
            EmitEvents = true;
            return true;
        }

        public bool UnlockAllYotogiSkillsActive(bool max = false)
        {
            if (selectedMaid == null) return false;
            EmitEvents = false;
            UnlockAllYotogiSkills(selectedMaid, max);
            EmitEvents = true;
            return true;
        }

        public bool UlockAllJobClassActive(bool max = false)
        {
            if (selectedMaid == null) return false;
            EmitEvents = false;
            UnlockAllJobClass(selectedMaid, max);
            EmitEvents = true;
            return true;
        }

        public bool UnlockAllYotogiClassActive(bool max = false)
        {
            if (selectedMaid == null) return false;
            EmitEvents = false;
            UnlockAllYotogiClass(selectedMaid, max);
            EmitEvents = true;
            return true;
        }

        public bool UnlockAllActive(bool max = false)
        {
            if (selectedMaid == null) return false;
            EmitEvents = false;
            UnlockAllYotogiClass(selectedMaid, max);
            UnlockAllJobClass(selectedMaid, max);
            UnlockAllYotogiSkills(selectedMaid, max);
            EmitEvents = true;
            return true;
        }

        public bool UnlockAllForAllMaids()
        {
            EmitEvents = false;
            foreach (Maid stockMaid in GameMain.Instance.CharacterMgr.GetStockMaidList())
            {
                UnlockAllYotogiClass(stockMaid, true);
                UnlockAllJobClass(stockMaid, true);
                UnlockAllYotogiSkills(stockMaid, true);
            }
            EmitEvents = true;
            return true;
        }

        public void SetAllFreeModeItemsVisible(bool toggle) { MiscHooks.EnableAllFreeModeItems = toggle; }
        public void SetAllNTRSkillsVisible(bool toggle) { MiscHooks.DisplayNTRSkills = toggle; }
        public void SetAllYotogiStagesVisible(bool toggle) { MiscHooks.EnableAllStagesVisible = toggle; }
        public void SetEnableAllDances(bool value) { MiscHooks.EnableAllDances = value; }
        public void SetUnlockRanges(bool value) { MathUtilHooks.UnlockRange = value; }
        public void SetShowAllYotogiSkills(bool value) { MiscHooks.EnableYotogiSkills = value; }
        public void SetEnableAllYotogiCommand(bool value) { MiscHooks.EnableAllCommands = value; }
        public void SetEnableAllScenarios(bool value) { MiscHooks.EnableAllScenarios = value; }
        public void SetEnableAllScheduleItems(bool value) { MiscHooks.EnableAllScheduleItems = value; }

        public void MaxCredits()
        {
            PlayerStatus.Status status = GameMain.Instance.CharacterMgr.status;
            status.casinoCoin = 999999999L;
            status.money = 999999999L;
        }

        public void MaxGrade()
        {
            PlayerStatus.Status status = GameMain.Instance.CharacterMgr.status;
            status.clubGrade = 5;
            status.baseClubEvaluation = 999;
            status.clubGauge = 100;
        }

        public void MaxFacilityGrades()
        {
            FieldInfo f = typeof(FacilityManager).GetField("m_FacilityExpArray", BindingFlags.Instance | BindingFlags.NonPublic);
            if (f != null)
            {
                Dictionary<int, SimpleExperienceSystem> dict = f.GetValue(GameMain.Instance.FacilityMgr) as Dictionary<int, SimpleExperienceSystem>;
                if (dict != null)
                {
                    foreach (KeyValuePair<int, SimpleExperienceSystem> item in dict)
                    {
                        ((IExperienceSystem)item.Value).SetLevel(((IExperienceSystem)item.Value).GetMaxLevel());
                    }
                }
            }
            Facility[] arr = GameMain.Instance.FacilityMgr.GetFacilityArray();
            for (int i = 0; i < arr.Length; i++)
            {
                Facility val = arr[i];
                if (val != null)
                {
                    ((IExperienceSystem)val.expSystem).SetLevel(((IExperienceSystem)val.expSystem).GetMaxLevel());
                    val.facilityValuation = 9999;
                    val.facilityExperienceValue = 9999;
                    val.facilityIncome = 999999999;
                }
            }
        }

        public void UnlockAllTrophies(bool enableAll = false)
        {
            Trophy.CreateData();
            if (enableAll)
            {
                FieldInfo f = typeof(Trophy).GetField("commonIdManager", BindingFlags.Static | BindingFlags.NonPublic);
                wf.CsvCommonIdManager val = f != null ? f.GetValue(null) as wf.CsvCommonIdManager : null;
                if (val != null)
                {
                    val.enabledIdList.Clear();
                    foreach (KeyValuePair<int, KeyValuePair<string, string>> kv in val.idMap.ToArray())
                        val.enabledIdList.Add(kv.Key);
                }
            }
            foreach (Trophy.Data allData in Trophy.GetAllDatas(false))
                GameMain.Instance.CharacterMgr.status.AddHaveTrophy(allData.id);
        }

        public void UnlockAllStockItems()
        {
            FieldInfo f = typeof(PlayerStatus.Status).GetField("havePartsItems_", BindingFlags.Instance | BindingFlags.NonPublic);
            if (f != null)
            {
                Dictionary<string, bool> dict = f.GetValue(GameMain.Instance.CharacterMgr.status) as Dictionary<string, bool>;
                if (dict != null)
                {
                    string[] keys = dict.Keys.ToArray();
                    for (int i = 0; i < keys.Length; i++) dict[keys[i]] = true;
                }
            }
            foreach (KeyValuePair<int, Shop.ItemDataBase> item in Shop.item_data_dic)
            {
                Shop.ItemDataEvent ev = item.Value as Shop.ItemDataEvent;
                if (ev != null)
                {
                    GameMain.Instance.CharacterMgr.status.AddHaveItem(ev.target_flag_name);
                }
                else
                {
                    GameMain.Instance.CharacterMgr.status.AddShopLineup(item.Value.id);
                    GameMain.Instance.CharacterMgr.status.SetShopLineupStatus(item.Value.id, (PlayerStatus.ShopItemStatus)2);
                }
            }
        }

        private void FixYotogiSkills(Maid maid)
        {
            int[] keyArray = maid.status.yotogiSkill.datas.GetKeyArray();
            for (int i = 0; i < keyArray.Length; i++)
            {
                Skill.Data d = Skill.Get(keyArray[i]);
                if (d != null && !d.IsExecPersonal(maid.status.personal))
                {
                    maid.status.yotogiSkill.Remove(keyArray[i]);
                }
            }
        }

        private void UnlockAllYotogiSkills(Maid maid, bool max)
        {
            EnsureGameTables();
            if (Skill.skill_data_list != null)
            {
                for (int i = 0; i < Skill.skill_data_list.Length; i++)
                {
                    if (Skill.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Data> item in Skill.skill_data_list[i])
                    {
                        YotogiSkillData val = maid.status.yotogiSkill.Get(item.Key) ?? maid.status.yotogiSkill.Add(item.Value);
                        if (max && val != null) ((IExperienceSystem)val.expSystem).SetLevel(((IExperienceSystem)val.expSystem).GetMaxLevel());
                    }
                }
            }
            if (Skill.Old.skill_data_list != null)
            {
                for (int i = 0; i < Skill.Old.skill_data_list.Length; i++)
                {
                    if (Skill.Old.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Old.Data> item2 in Skill.Old.skill_data_list[i])
                    {
                        YotogiSkillData val2 = maid.status.yotogiSkill.Get(item2.Key) ?? maid.status.yotogiSkill.Add(item2.Value);
                        if (max && val2 != null) ((IExperienceSystem)val2.expSystem).SetLevel(((IExperienceSystem)val2.expSystem).GetMaxLevel());
                    }
                }
            }
            FixYotogiSkills(maid);
        }

        private void UnlockAllJobClass(Maid maid, bool max)
        {
            EnsureGameTables();
            foreach (JobClass.Data allData in JobClass.GetAllDatas(true))
            {
                ClassData<JobClass.Data> val = maid.status.jobClass.Get(allData.id) ?? maid.status.jobClass.Add(allData, true, true);
                if (max && val != null) ((IExperienceSystem)val.expSystem).SetLevel(((IExperienceSystem)val.expSystem).GetMaxLevel());
            }
        }

        private void UnlockAllYotogiClass(Maid maid, bool max)
        {
            EnsureGameTables();
            foreach (YotogiClass.Data allData in YotogiClass.GetAllDatas(true))
            {
                ClassData<YotogiClass.Data> val = maid.status.yotogiClass.Get(allData.id) ?? maid.status.yotogiClass.Add(allData, true, true);
                if (max && val != null) ((IExperienceSystem)val.expSystem).SetLevel(((IExperienceSystem)val.expSystem).GetMaxLevel());
            }
        }

        private void MaxAll(Maid maid)
        {
            GloballyUnlocked = true;
            MaidStatus.Status status = maid.status;
            foreach (KeyValuePair<string, MethodInfo> ms in maidSetters)
            {
                if (maxBlacklist.Contains(ms.Key)) continue;
                object obj = null;
                Type pt = ms.Value.GetParameters()[0].ParameterType;
                if (pt == typeof(int)) obj = 99999;
                else if (pt == typeof(long)) obj = 99999L;
                if (ms.Key.Equals("studyRate", StringComparison.InvariantCultureIgnoreCase)) obj = 0;
                if (obj != null) ms.Value.Invoke(status, new object[] { obj });
            }
            foreach (YotogiSkillData val in status.yotogiSkill.datas.GetValueArray())
                ((IExperienceSystem)val.expSystem).SetLevel(((IExperienceSystem)val.expSystem).GetMaxLevel());
            foreach (WorkData wd in status.workDatas.GetValueArray())
            {
                wd.level = 10;
                wd.playCount = 9999u;
            }
            GloballyUnlocked = false;
        }

        public void DisconnectEventHander()
        {
            eventServer.Disconnect();
        }

        private IEnumerator EmitLoop()
        {
            while (true)
            {
                yield return new WaitForFixedUpdate();
                eventServer.EmitEvents();
            }
        }

        private void InitEventEmitter()
        {
            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Creating event emitter MaidFildderEventEmitter");
            eventServer = new PipeEventEmitter("MaidFildderEventEmitter");
            parent.StartCoroutine(EmitLoop());
        }

        private void Emit(string eventName, Dictionary<string, object> arguments)
        {
            if (eventServer != null && eventServer.IsConnected && EmitEvents)
            {
                eventServer.AddEvent(eventName, arguments);
            }
        }

        private static void EnsureGameTables()
        {
            try { Feature.CreateData(); } catch (Exception) { }
            try { Propensity.CreateData(); } catch (Exception) { }
            try { JobClass.CreateData(); } catch (Exception) { }
            try { YotogiClass.CreateData(); } catch (Exception) { }
            try { Personal.CreateData(); } catch (Exception) { }
            try { Skill.CreateData(); } catch (Exception) { }
            try { Skill.Old.CreateData(); } catch (Exception) { }
        }

        public Dictionary<string, object> GetGameInfo()
        {
            EnsureGameTables();
            Dictionary<string, object> info = new Dictionary<string, object>();
            info["feature_list"] = GetFeatureInfo();
            info["propensity_list"] = GetPropensityInfo();
            info["relation"] = GetEnumInfo<Relation>();
            info["additional_relation"] = GetEnumInfo<AdditionalRelation>();
            info["seikeiken"] = GetEnumInfo<Seikeiken>();
            info["contract"] = GetEnumInfo<Contract>();
            info["heroine_type"] = GetEnumInfo<HeroineType>();
            info["feeling"] = GetEnumInfo<Feeling>();
            info["job_class_list"] = GetJobClassInfo();
            info["yotogi_class_list"] = GetYotogiClassInfo();
            info["personal_list"] = GetPersonalInfo();
            info["yotogi_skills"] = GetYotogiSkillInfo();
            info["maid_status_settable"] = GetLockableMaidStatusValueInfo();
            info["maid_bonus_status"] = GetMaidBonusStatusInfo();
            info["player_status_settable"] = GetLockableClubStatusInfo();
            info["work_data"] = GetWorkInfo();
            return info;
        }

        private void InitGameMain()
        {
            GameMainHooks.DeserializeStarting += delegate
            {
                IsDeserializing = true;
                SelectActiveMaid(null);
                maidLockList.Clear();
                Emit("deserialize_start", new Dictionary<string, object>());
            };
            GameMainHooks.DeserializeEnded += delegate(object sender, DeserializeEventArgs args)
            {
                IsDeserializing = false;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["success"] = args.Success;
                Emit("deserialize_done", d);
                if (args.Success) InitMaidList();
            };
        }

        private Dictionary<string, string> GetLockableClubStatusInfo()
        {
            return typeof(PlayerStatus.Status).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(delegate(PropertyInfo p) { return p.CanWrite && !p.PropertyType.IsEnum && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)); })
                .ToDictionary(
                    delegate(PropertyInfo p) { return p.Name; },
                    delegate(PropertyInfo p) { return p.PropertyType.IsNativeType() ? p.PropertyType.FullName : "System.String"; });
        }

        private List<object> GetWorkInfo()
        {
            List<object> list = new List<object>();
            try
            {
                if (ScheduleCSVData.AllData != null)
                {
                    foreach (KeyValuePair<int, ScheduleCSVData.ScheduleBase> d in ScheduleCSVData.AllData)
                    {
                        Dictionary<string, object> item = new Dictionary<string, object>();
                        item["id"] = d.Value.id;
                        item["name"] = d.Value.name;
                        item["work_type"] = d.Value.type;
                        list.Add(item);
                    }
                }
            }
            catch (Exception ex)
            {
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Warning, "GetWorkInfo failed: " + ex.Message);
            }
            return list;
        }

        private List<object> GetMaidBonusStatusInfo()
        {
            return typeof(BonusStatus).GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Select(delegate(FieldInfo f) { return (object)f.Name; }).ToList();
        }

        private Dictionary<string, string> GetLockableMaidStatusValueInfo()
        {
            return typeof(MaidStatus.Status).GetProperties(BindingFlags.Instance | BindingFlags.Public)
                .Where(delegate(PropertyInfo p) { return p.GetSetMethod() != null && !p.PropertyType.IsEnum && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)); })
                .ToDictionary(
                    delegate(PropertyInfo p) { return p.Name; },
                    delegate(PropertyInfo p) { return p.PropertyType.IsNativeType() ? p.PropertyType.FullName : "System.String"; });
        }

        private List<object> GetYotogiSkillInfo()
        {
            List<object> list = new List<object>();
            try
            {
                if (Skill.skill_data_list != null)
                {
                    for (int i = 0; i < Skill.skill_data_list.Length; i++)
                    {
                        if (Skill.skill_data_list[i] == null) continue;
                        foreach (KeyValuePair<int, Skill.Data> item in Skill.skill_data_list[i])
                        {
                            Dictionary<string, object> d = new Dictionary<string, object>();
                            d["id"] = item.Value.id;
                            d["name"] = item.Value.name;
                            list.Add(d);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Warning, "GetYotogiSkillInfo failed: " + ex.Message);
            }
            return list;
        }

        private List<object> GetPersonalInfo()
        {
            List<object> list = new List<object>();
            foreach (Personal.Data allData in Personal.GetAllDatas(true))
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = allData.id;
                d["name"] = allData.uniqueName;
                list.Add(d);
            }
            return list;
        }

        private List<object> GetYotogiClassInfo()
        {
            List<object> list = new List<object>();
            foreach (YotogiClass.Data allData in YotogiClass.GetAllDatas(true))
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = allData.id;
                d["name"] = allData.uniqueName;
                list.Add(d);
            }
            return list;
        }

        private List<object> GetJobClassInfo()
        {
            List<object> list = new List<object>();
            foreach (JobClass.Data allData in JobClass.GetAllDatas(true))
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = allData.id;
                d["name"] = allData.uniqueName;
                list.Add(d);
            }
            return list;
        }

        private List<object> GetPropensityInfo()
        {
            List<object> list = new List<object>();
            foreach (Propensity.Data allData in Propensity.GetAllDatas(true))
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = allData.id;
                d["name"] = allData.uniqueName;
                list.Add(d);
            }
            return list;
        }

        private List<object> GetFeatureInfo()
        {
            List<object> list = new List<object>();
            foreach (Feature.Data allData in Feature.GetAllDatas(true))
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["id"] = allData.id;
                d["name"] = allData.uniqueName;
                list.Add(d);
            }
            return list;
        }

        private static Dictionary<string, object> GetEnumInfo<T>()
        {
            Dictionary<string, object> dict = new Dictionary<string, object>();
            foreach (object value in Enum.GetValues(typeof(T)))
            {
                dict[value.ToString()] = (int)value;
            }
            return dict;
        }

        private Dictionary<string, bool> GetLocks(string guid)
        {
            Dictionary<string, bool> value;
            if (!maidLockList.TryGetValue(guid, out value))
            {
                value = new Dictionary<string, bool>();
                maidLockList[guid] = value;
            }
            return value;
        }

        public Dictionary<string, object> SelectActiveMaid(string guid)
        {
            selectedMaidGuid = guid;
            if (guid == null)
            {
                selectedMaid = null;
                return null;
            }
            selectedMaid = GetMaid(guid);
            maidStatusWatcher.Set(selectedMaid.status);
            return ReadMaidData(selectedMaid);
        }

        public void SetMaidPropertyActive(string property, object value)
        {
            if (selectedMaid != null) SetMaidProperty(selectedMaid, property, value);
        }

        public void SetPersonalActive(object personalId)
        {
            if (selectedMaid != null) SetPersonal(selectedMaid, personalId);
        }

        public void SetCurrentJobClassActive(object classId)
        {
            if (selectedMaid != null) SetCurrentJobClass(selectedMaid, classId);
        }

        public void SetCurrentYotogiClassActive(object classId)
        {
            if (selectedMaid != null) SetCurrentYotogiClass(selectedMaid, classId);
        }

        public void SetContractActive(int contract)
        {
            if (selectedMaid != null) SetContract(selectedMaid, contract);
        }

        public void SetCurSeikeikenActive(int seikeiken)
        {
            if (selectedMaid != null) SetCurSeikeiken(selectedMaid, seikeiken);
        }

        public void SetInitSeikeikenActive(int seikeiken)
        {
            if (selectedMaid != null) SetInitSeikeiken(selectedMaid, seikeiken);
        }

        public bool ToggleActiveMaidLock(string propertyName, bool value)
        {
            if (selectedMaid == null) return false;
            return TogglePropertyLock(selectedMaidGuid, propertyName, value);
        }

        public void ToggleActiveMaidPropensity(object propensityId, bool toggle)
        {
            if (selectedMaid != null) TogglePropensity(selectedMaid, propensityId, toggle);
        }

        public void ToggleActiveMaidFeature(object propensityId, bool toggle)
        {
            if (selectedMaid != null) ToggleFeature(selectedMaid, propensityId, toggle);
        }

        public void SetWorkLevelActiveMaid(object id, object level)
        {
            if (selectedMaid != null) SetWorkDataLevel(selectedMaid, id, level);
        }

        public void SetWorkPlayCountActive(object id, object playCount)
        {
            if (selectedMaid != null) SetWorkPlayCount(selectedMaid, id, playCount);
        }

        public void SetNoonWorkActive(object id)
        {
            if (selectedMaid != null) SetNoonWork(selectedMaid, id);
        }

        public void SetNightWorkActive(object id)
        {
            if (selectedMaid != null) SetNightWork(selectedMaid, id);
        }

        public void ToggleYotogiSkillActive(object id, bool state)
        {
            if (selectedMaid != null) ToggleYotogiSkill(selectedMaid, id, state);
        }

        public void SetYotogiSkillLevelActive(object id, object level)
        {
            if (selectedMaid != null) SetYotogiSkillLevel(selectedMaid, id, level);
        }

        public void SetYotogiSkillExpActive(object id, object exp)
        {
            if (selectedMaid != null) SetYotogiSkillExp(selectedMaid, id, exp);
        }

        public void SetYotogiSkillPlayCountActive(object id, object playCount)
        {
            if (selectedMaid != null) SetYotogiSkillPlayCount(selectedMaid, id, playCount);
        }

        internal void InitMaidList()
        {
            maidLockList.Clear();
            foreach (Maid stockMaid in GameMain.Instance.CharacterMgr.GetStockMaidList())
            {
                AddMaid(stockMaid);
            }
        }

        internal void AddMaid(Maid maid)
        {
            if (maid == null || maid.status == null || maidLockList == null) return;
            Dictionary<string, bool> dict = new Dictionary<string, bool>();
            maidLockList[maid.status.guid] = dict;
            foreach (string key in maidSetters.Keys) dict[key] = false;
        }

        internal void RemoveMaid(Maid maid)
        {
            if (maid != null && maid.status != null && maidLockList != null)
                maidLockList.Remove(maid.status.guid);
        }

        private void InitMaidMgr()
        {
            CharacterMgrHooks.MaidAdded += OnMaidAdded;
            CharacterMgrHooks.MaidBanished += OnMaidBanished;
        }

        private void OnMaidBanished(object sender, MaidChangeEventArgs e)
        {
            if (IsDeserializing || e.Maid == null || e.Maid.status == null) return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["maid_id"] = e.Maid.status.guid;
            Emit("maid_removed", d);
            RemoveMaid(e.Maid);
        }

        private void OnMaidAdded(object sender, MaidChangeEventArgs e)
        {
            if (IsDeserializing || e.Maid == null || e.Maid.status == null) return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["maid"] = ReadBasicMaidData(e.Maid);
            Emit("maid_added", d);
            AddMaid(e.Maid);
        }

        public string[] GetPlayerStatusList()
        {
            return playerSetters.Keys.ToArray();
        }

        public void SetPlayerData(string valueName, object value)
        {
            MethodInfo setter;
            if (!playerSetters.TryGetValue(valueName, out setter))
                throw new ArgumentException("There is no such value name: " + valueName);
            Type pt = setter.GetParameters()[0].ParameterType;
            object converted = Convert.ChangeType(value, pt);
            bool wasLocked;
            if (playerStatusLocks.TryGetValue(valueName, out wasLocked))
                playerStatusLocks[valueName] = false;
            setter.Invoke(GameMain.Instance.CharacterMgr.status, new object[] { converted });
            if (wasLocked)
                playerStatusLocks[valueName] = true;
        }

        public object GetPlayerData(string valueName)
        {
            MethodInfo getter;
            if (!playerGetters.TryGetValue(valueName, out getter))
                throw new ArgumentException("There is no getter for: " + valueName);
            return getter.Invoke(GameMain.Instance.CharacterMgr.status, new object[0]);
        }

        public Dictionary<string, object> GetAllPlayerData()
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            Dictionary<string, object> props = new Dictionary<string, object>();
            PlayerStatus.Status status = GameMain.Instance.CharacterMgr.status;
            foreach (KeyValuePair<string, MethodInfo> kv in playerSetters)
            {
                MethodInfo getter;
                if (playerGetters.TryGetValue(kv.Key, out getter))
                {
                    props[kv.Key] = getter.Invoke(status, new object[0]);
                }
            }
            result["props"] = props;
            result["locked_props"] = playerStatusLocks.Where(delegate(KeyValuePair<string, bool> p) { return p.Value; })
                .Select(delegate(KeyValuePair<string, bool> p) { return p.Key; }).ToList();
            return result;
        }

        public void TogglePlayerStatusLock(string prop, bool state)
        {
            playerStatusLocks[prop] = state;
        }

        private void ShouldPlayerPropChange(object sender, PlayerStatusChangeArgs e)
        {
            bool locked;
            if (playerStatusLocks.TryGetValue(e.Status, out locked))
                e.Locked = locked;
        }

        private void OnPlayerStatusChanged(object sender, PlayerStatusChangeArgs e)
        {
            if (GameMain.Instance == null || GameMain.Instance.CharacterMgr == null || GameMain.Instance.CharacterMgr.status == null) return;
            MethodInfo getter;
            if (!playerGetters.TryGetValue(e.Status, out getter)) return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["prop_name"] = e.Status;
            d["value"] = getter.Invoke(GameMain.Instance.CharacterMgr.status, new object[0]);
            Emit("player_prop_changed", d);
        }

        private void InitPlayerStatus()
        {
            playerSetters = new Dictionary<string, MethodInfo>();
            playerGetters = new Dictionary<string, MethodInfo>();
            playerStatusLocks = new Dictionary<string, bool>();
            PlayerStatusHooks.ShouldPropertyChange += ShouldPlayerPropChange;
            PlayerStatusHooks.PropertyChanged += OnPlayerStatusChanged;
            foreach (PropertyInfo prop in typeof(PlayerStatus.Status).GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                MethodInfo gm = prop.GetGetMethod();
                MethodInfo sm = prop.GetSetMethod();
                if (sm != null && gm != null)
                {
                    playerSetters[prop.Name] = sm;
                    playerStatusLocks[prop.Name] = false;
                }
                if (gm != null)
                {
                    playerGetters[prop.Name] = gm;
                }
            }
        }

        public Dictionary<string, string> GetMaidList()
        {
            return GameMain.Instance.CharacterMgr.GetStockMaidList()
                .ToDictionary(
                    delegate(Maid m) { return m.status.guid; },
                    delegate(Maid m) { return m.status.fullNameEnStyle; });
        }

        public List<Dictionary<string, object>> GetAllStockMaids()
        {
            return GameMain.Instance.CharacterMgr.GetStockMaidList().Select(ReadMaidData).ToList();
        }

        public List<Dictionary<string, object>> GetAllStockMaidsBasic()
        {
            return GameMain.Instance.CharacterMgr.GetStockMaidList().Select(ReadBasicMaidData).ToList();
        }

        public string[] GetMaidParameterList()
        {
            return maidSetters.Keys.ToArray();
        }

        public object GetMaidProperty(string maidId, string propertyName)
        {
            MethodInfo getter;
            if (maidGetters.TryGetValue(propertyName, out getter))
                return getter.Invoke(GetMaid(maidId).status, new object[0]);
            FieldInfo fi;
            if (maidFields.TryGetValue(propertyName, out fi))
                return fi.GetValue(GetMaid(maidId).status);
            throw new ArgumentException("No such property: " + propertyName, "propertyName");
        }

        public void SetPersonal(string maidId, int personalId) { SetPersonal(GetMaid(maidId), personalId); }
        public void SetCurrentJobClass(string maidId, object classId) { SetCurrentJobClass(GetMaid(maidId), classId); }
        public void SetCurrentYotogiClass(string maidId, object classId) { SetCurrentYotogiClass(GetMaid(maidId), classId); }
        public void SetContract(string maidId, int contract) { SetContract(GetMaid(maidId), contract); }
        public void SetCurSeikeiken(string maidId, int seikeiken) { SetCurSeikeiken(GetMaid(maidId), seikeiken); }
        public void SetInitSeikeiken(string maidId, int seikeiken) { SetInitSeikeiken(GetMaid(maidId), seikeiken); }
        public void SetMaidProperty(string maidId, string propertyName, object value) { SetMaidProperty(GetMaid(maidId), propertyName, value); }

        public bool TogglePropertyLock(string maidId, string propertyName, bool value)
        {
            Dictionary<string, bool> locks;
            if (!maidLockList.TryGetValue(maidId, out locks)) return false;
            locks[propertyName] = value;
            return value;
        }

        public void TogglePropensity(string maidId, object propensityId, bool toggle) { TogglePropensity(GetMaid(maidId), propensityId, toggle); }
        public void ToggleFeature(string maidId, object propensityId, bool toggle) { ToggleFeature(GetMaid(maidId), propensityId, toggle); }
        public void SetWorkDataLevel(string maidId, object id, object level) { SetWorkDataLevel(GetMaid(maidId), id, level); }
        public void SetWorkPlayCount(string maidId, object id, object playCount) { SetWorkPlayCount(GetMaid(maidId), id, playCount); }
        public void SetNoonWork(string maidId, object id) { SetNoonWork(GetMaid(maidId), id); }
        public void SetNightWork(string maidId, object id) { SetNightWork(GetMaid(maidId), id); }

        public Dictionary<string, object> GetMaidData(string maidId)
        {
            return ReadMaidData(GetMaid(maidId));
        }

        public Dictionary<int, object> GetYotogiSkillData(string maidId)
        {
            return ReadYotogiSkillData(GetMaid(maidId));
        }

        public void TogglePropensity(Maid maid, object propensityId, bool toggle)
        {
            int num = Convert.ToInt32(propensityId);
            if (toggle) maid.status.AddPropensity(num);
            else maid.status.RemovePropensity(num);
        }

        public void ToggleFeature(Maid maid, object propensityId, bool toggle)
        {
            int num = Convert.ToInt32(propensityId);
            if (toggle) maid.status.AddFeature(num);
            else maid.status.RemoveFeature(num);
        }

        private void SetCurrentYotogiClass(Maid maid, object classId)
        {
            YotogiClass.Data data = YotogiClass.GetData(Convert.ToInt32(classId));
            if (!maid.status.yotogiClass.Contains(data.id))
                maid.status.yotogiClass.Add(data, true, true);
            maid.status.ChangeYotogiClass(data);
        }

        private void SetPersonal(Maid maid, object personalId)
        {
            maid.status.SetPersonal(Convert.ToInt32(personalId));
        }

        private void SetCurrentJobClass(Maid maid, object classId)
        {
            int num = Convert.ToInt32(classId);
            JobClass.Data data = JobClass.GetData(num);
            if (!maid.status.jobClass.Contains(data.id))
                maid.status.jobClass.Add(data, true, true);
            maid.status.ChangeJobClass(num);
        }

        private void SetContract(Maid maid, int contract) { maid.status.contract = (Contract)contract; }
        private void SetCurSeikeiken(Maid maid, int seikeiken) { maid.status.seikeiken = (Seikeiken)seikeiken; }
        private void SetInitSeikeiken(Maid maid, int seikeiken) { maid.status.initSeikeiken = (Seikeiken)seikeiken; }
        private void SetWorkDataLevel(Maid maid, object id, object level) { maid.status.SetWorkDataLevel(Convert.ToInt32(id), Convert.ToInt32(level)); }

        private void SetWorkPlayCount(Maid maid, object id, object playCount)
        {
            int num = Convert.ToInt32(id);
            uint target = Convert.ToUInt32(playCount);
            uint cur = maid.status.workDatas.ContainsKey(num) ? maid.status.workDatas[num].playCount : 0u;
            maid.status.AddWorkDataPlayCount(num, (int)(target - cur));
        }

        private void SetNoonWork(Maid maid, object id) { maid.status.noonWorkId = Convert.ToInt32(id); }
        private void SetNightWork(Maid maid, object id) { maid.status.nightWorkId = Convert.ToInt32(id); }

        private void ToggleYotogiSkill(Maid maid, object id, bool state)
        {
            int num = Convert.ToInt32(id);
            if (state) maid.status.yotogiSkill.Add(num);
            else maid.status.yotogiSkill.Remove(num);
        }

        private void SetYotogiSkillLevel(Maid maid, object id, object level)
        {
            int num = Convert.ToInt32(id);
            ((IExperienceSystem)(maid.status.yotogiSkill.Get(num) ?? maid.status.yotogiSkill.Add(num)).expSystem).SetLevel(Convert.ToInt32(level));
        }

        private void SetYotogiSkillExp(Maid maid, object id, object exp)
        {
            int num = Convert.ToInt32(id);
            ((IExperienceSystem)(maid.status.yotogiSkill.Get(num) ?? maid.status.yotogiSkill.Add(num)).expSystem).SetTotalExp(Convert.ToInt32(exp));
        }

        private void SetYotogiSkillPlayCount(Maid maid, object id, object playCount)
        {
            int num = Convert.ToInt32(id);
            (maid.status.yotogiSkill.Get(num) ?? maid.status.yotogiSkill.Add(num)).playCount = Convert.ToUInt32(playCount);
        }

        private void SetMaidProperty(Maid maid, string propertyName, object value)
        {
            FieldInfo fi = null;
            MethodInfo setter = null;
            if (!maidSetters.TryGetValue(propertyName, out setter) && !maidFields.TryGetValue(propertyName, out fi))
                throw new ArgumentException("No such property: " + propertyName, "propertyName");

            Type targetType = setter != null ? setter.GetParameters()[0].ParameterType : fi.FieldType;
            object converted = targetType.IsEnum
                ? Enum.ToObject(targetType, Convert.ToInt32(value))
                : Convert.ChangeType(value, targetType);

            try
            {
                if (setter != null)
                {
                    Dictionary<string, bool> locks = GetLocks(maid.status.guid);
                    bool wasLocked;
                    locks.TryGetValue(propertyName, out wasLocked);
                    locks[propertyName] = false;
                    setter.Invoke(maid.status, new object[] { converted });
                    locks[propertyName] = wasLocked;
                }
                else
                {
                    fi.SetValue(maid.status, converted);
                }
            }
            catch (Exception ex)
            {
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Error, "SetMaidProperty(" + propertyName + ") failed: " + (ex.InnerException ?? ex));
            }
        }

        private Maid GetMaid(string maidId)
        {
            string id = maidId.ToLower(CultureInfo.InvariantCulture);
            Maid[] arr = GameMain.Instance.CharacterMgr.GetStockMaidList()
                .Where(delegate(Maid m) { return m.status.guid.ToLower(CultureInfo.InvariantCulture).StartsWith(id); })
                .ToArray();
            if (arr.Length == 0)
                throw new ArgumentException("No such maid with ID: " + maidId, "maidId");
            if (arr.Length > 1)
                throw new ArgumentException("Multiple maids match ID prefix: " + maidId, "maidId");
            return arr[0];
        }

        private Dictionary<string, object> ReadBasicMaidData(Maid maid)
        {
            if (maid == null || maid.status == null) return null;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = maid.status.guid;
            d["firstName"] = maid.status.firstName;
            d["lastName"] = maid.status.lastName;
            d["thumbnail"] = ImageUtils.SafeEncodeToPNG(maid.GetThumIcon());
            return d;
        }

        private Dictionary<int, object> ReadYotogiSkillData(Maid maid)
        {
            Dictionary<int, object> dict = new Dictionary<int, object>();
            foreach (YotogiSkillData val in maid.status.yotogiSkill.datas.GetValueArray())
            {
                if (val == null || val.data == null) continue;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["level"] = val.level;
                d["cur_exp"] = val.currentExp;
                d["play_count"] = val.playCount;
                dict[val.data.id] = d;
            }
            foreach (YotogiSkillData val2 in maid.status.yotogiSkill.oldDatas.GetValueArray())
            {
                if (val2 == null || val2.oldData == null) continue;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["level"] = val2.level;
                d["cur_exp"] = val2.currentExp;
                d["play_count"] = val2.playCount;
                dict[val2.oldData.id] = d;
            }
            return dict;
        }

        private Dictionary<string, object> ReadMaidData(Maid maid)
        {
            if (maid == null || maid.status == null) return null;
            Dictionary<string, object> result = new Dictionary<string, object>();
            Dictionary<string, object> props = new Dictionary<string, object>();

            foreach (KeyValuePair<string, MethodInfo> kv in maidGetters)
            {
                if (!maidSetters.ContainsKey(kv.Key)) continue;
                try
                {
                    object val = kv.Value.Invoke(maid.status, new object[0]);
                    props[kv.Key] = kv.Value.ReturnType.IsEnum ? (int)val : val;
                }
                catch (Exception ex)
                {
                    COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Warning, "ReadMaidData getter " + kv.Key + " error: " + (ex.InnerException != null ? ex.InnerException.Message : ex.Message));
                }
            }
            foreach (KeyValuePair<string, FieldInfo> kv in maidFields)
            {
                object val = kv.Value.GetValue(maid.status);
                props[kv.Key] = kv.Value.FieldType.IsEnum ? (int)val : val;
            }

            props["personal"] = maid.status.personal != null ? maid.status.personal.id : 0;
            props["current_job_class_id"] = (maid.status.selectedJobClass != null && maid.status.selectedJobClass.data != null) ? maid.status.selectedJobClass.data.id : 0;
            props["current_yotogi_class_id"] = (maid.status.selectedYotogiClass != null && maid.status.selectedYotogiClass.data != null) ? maid.status.selectedYotogiClass.data.id : 0;
            result["properties"] = props;

            Dictionary<int, object> workLevels = new Dictionary<int, object>();
            Dictionary<int, object> workCounts = new Dictionary<int, object>();
            foreach (int num in maid.status.workDatas.GetKeyArray())
            {
                WorkData wd = maid.status.workDatas[num];
                workLevels[num] = wd.level;
                workCounts[num] = wd.playCount;
            }
            result["work_levels"] = workLevels;
            result["work_play_counts"] = workCounts;

            Dictionary<string, object> locksOut = new Dictionary<string, object>();
            foreach (KeyValuePair<string, bool> lk in GetLocks(maid.status.guid))
                locksOut[lk.Key] = lk.Value;
            result["prop_locks"] = locksOut;

            Dictionary<string, object> bonusOut = new Dictionary<string, object>();
            if (bonusStatusField != null)
            {
                object bs = bonusStatusField.GetValue(maid.status);
                if (bs != null)
                {
                    for (int i = 0; i < bonusStatusFields.Length; i++)
                        bonusOut[bonusStatusFields[i].Name] = bonusStatusFields[i].GetValue(bs);
                }
            }
            result["bonus_properties"] = bonusOut;

            Dictionary<string, object> jcOut = new Dictionary<string, object>();
            foreach (ClassData<JobClass.Data> cd in maid.status.jobClass.datas.GetValueArray())
            {
                if (cd == null || cd.data == null) continue;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["level"] = cd.level;
                d["cur_exp"] = cd.cur_exp;
                jcOut[cd.data.id.ToString()] = d;
            }
            result["job_class_data"] = jcOut;

            Dictionary<string, object> ycOut = new Dictionary<string, object>();
            foreach (ClassData<YotogiClass.Data> cd in maid.status.yotogiClass.datas.GetValueArray())
            {
                if (cd == null || cd.data == null) continue;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["level"] = cd.level;
                d["cur_exp"] = cd.cur_exp;
                ycOut[cd.data.id.ToString()] = d;
            }
            result["yotogi_class_data"] = ycOut;

            result["yotogi_skill_data"] = ReadYotogiSkillData(maid);
            result["feature_ids"] = maid.status.features.GetValueArray().Select(delegate(Feature.Data f) { return f.id; }).ToArray();
            result["propensity_ids"] = maid.status.propensitys.GetValueArray().Select(delegate(Propensity.Data p) { return p.id; }).ToArray();
            result["maid_thumbnail"] = ImageUtils.SafeEncodeToPNG(maid.GetThumIcon());
            result["guid"] = maid.status.guid;
            return result;
        }

        private void OnPropertyChange(object sender, MaidStatusChangeEventArgs args)
        {
            if (IsDeserializing || args.Status == null || string.IsNullOrEmpty(args.Status.guid)
                || !args.Status.guid.Equals(selectedMaidGuid, StringComparison.CurrentCultureIgnoreCase))
                return;

            object obj;
            if (args.HasValue)
            {
                obj = args.Value;
            }
            else
            {
                MethodInfo getter;
                if (!maidGetters.TryGetValue(args.PropertyName, out getter)) return;
                obj = getter.Invoke(args.Status, new object[0]);
                if (getter.ReturnType.IsEnum) obj = (int)obj;
            }

            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = args.Status.guid;
            d["property_name"] = args.PropertyName;
            d["value"] = obj;
            Emit("maid_prop_changed", d);
        }

        private void CheckPropertyShouldChange(object sender, MaidStatusSetEventArgs args)
        {
            if (IsDeserializing || args.Maid == null || args.Maid.status == null) return;
            Dictionary<string, bool> locks;
            if (maidLockList.TryGetValue(args.Maid.status.guid, out locks))
            {
                bool locked;
                if (locks.TryGetValue(args.PropertyName, out locked))
                    args.Block = !GloballyUnlocked && locked;
            }
        }

        private void OnPropFeatureChanged(object sender, PropFeatureChangeEventArgs args)
        {
            if (IsDeserializing || args.Maid == null || args.Maid.status == null
                || !args.Maid.status.guid.Equals(selectedMaidGuid, StringComparison.CurrentCultureIgnoreCase))
                return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = args.Maid.status.guid;
            d["id"] = args.ID;
            d["selected"] = args.Selected;
            Emit(args.Type + "_changed", d);
        }

        private void OnWorkDataChanged(object sender, WorkDataChangeEventArgs args)
        {
            if (IsDeserializing || args.Maid == null || args.Maid.status == null
                || !args.Maid.status.guid.Equals(selectedMaidGuid, StringComparison.CurrentCultureIgnoreCase))
                return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = args.Maid.status.guid;
            d["id"] = args.ID;
            d["level"] = args.Level;
            d["play_count"] = args.PlayCount;
            Emit("work_data_changed", d);
        }

        private void OnYotogiSkillChanged(object sender, YotogiSkillEventArgs args)
        {
            if (IsDeserializing || args.Maid == null || args.Maid.status == null
                || !args.Maid.status.guid.Equals(selectedMaidGuid, StringComparison.CurrentCultureIgnoreCase))
                return;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = args.Maid.status.guid;
            d["skill_id"] = args.SkillId;
            Emit("yotogi_skill_" + args.Event, d);
        }

        private void OnOldMaidDeserialized(object sender, OldMaidDeserializedEventArgs e)
        {
            if (e.OldGuid != null && maidLockList.ContainsKey(e.OldGuid))
            {
                maidLockList[e.Maid.status.guid] = maidLockList[e.OldGuid];
                maidLockList.Remove(e.OldGuid);
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["old_guid"] = e.OldGuid;
            d["new_guid"] = e.Maid.status.guid;
            d["firstName"] = e.Maid.status.firstName;
            d["lastName"] = e.Maid.status.lastName;
            d["thumbnail"] = ImageUtils.SafeEncodeToPNG(e.Maid.GetThumIcon());
            Emit("old_maid_deserialized", d);
        }

        private void OnStatusUpdate(string name, object val)
        {
            if (IsDeserializing || selectedMaid == null) return;
            if (val != null && val.GetType().IsEnum) val = (int)val;
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["guid"] = selectedMaidGuid;
            d["property_name"] = name;
            d["value"] = val;
            Emit("maid_prop_changed", d);
        }

        public void UpdateActiveMaidStatus()
        {
            if (selectedMaid != null && selectedMaid.status != null && maidStatusWatcher != null)
            {
                maidStatusWatcher.Update(selectedMaid.status);
            }
        }

        private void InitMaidStatus()
        {
            maidStatusWatcher = FieldWatcher.CreateWatcher<MaidStatus.Status>();
            maidStatusWatcher.OnValueChanged = OnStatusUpdate;
            bonusStatusField = typeof(MaidStatus.Status).GetField("bonusStatus", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            bonusStatusFields = typeof(BonusStatus).GetFields(BindingFlags.Instance | BindingFlags.Public);
            maidSetters = new Dictionary<string, MethodInfo>();
            maidGetters = new Dictionary<string, MethodInfo>();
            maidFields = new Dictionary<string, FieldInfo>();

            foreach (PropertyInfo prop in typeof(MaidStatus.Status).GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                MethodInfo gm = prop.GetGetMethod();
                MethodInfo sm = prop.GetSetMethod();
                if (gm != null && (gm.ReturnType.IsPrimitive || gm.ReturnType == typeof(string) || gm.ReturnType.IsEnum))
                    maidGetters[prop.Name] = gm;
                if (sm != null)
                    maidSetters[prop.Name] = sm;
            }
            foreach (FieldInfo fi in typeof(MaidStatus.Status).GetFields(BindingFlags.Instance | BindingFlags.Public))
            {
                if (fi.FieldType.IsValueType || fi.FieldType.IsEnum || fi.FieldType == typeof(string))
                    maidFields[fi.Name] = fi;
            }

            MaidStatusHooks.PropertyChanged += OnPropertyChange;
            MaidStatusHooks.WorkDataChanged += OnWorkDataChanged;
            MaidStatusHooks.PropFeatureChanged += OnPropFeatureChanged;
            MaidStatusHooks.OldMaidDeserialized += OnOldMaidDeserialized;
            MaidStatusHooks.ProprtyShouldChange += CheckPropertyShouldChange;
            YotogiSkillHooks.SkillInfoChanged += OnYotogiSkillChanged;
            MaidStatusHooks.ThumbnailChanged += delegate(object sender, MaidEventArgs args)
            {
                if (IsDeserializing || args.Maid == null || args.Maid.status == null) return;
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["guid"] = args.Maid.status.guid;
                d["thumb"] = ImageUtils.SafeEncodeToPNG(args.Maid.GetThumIcon());
                Emit("maid_thumbnail_changed", d);
            };
        }
    }
}

namespace COM3D2.MaidFiddler.Core.IPC
{
    public interface IMessageData { }

    public class Call : IMessageData
    {
        [MessagePackMember(0, Name = "args")]
        public IList<object> Args { get; set; }

        [MessagePackMember(1, Name = "method")]
        public string Method { get; set; }
    }

    public class Response : IMessageData
    {
        [MessagePackMember(0, Name = "result")]
        public object Result { get; set; }
    }

    public class Error : IMessageData
    {
        [MessagePackMember(0, Name = "err_message")]
        public string ErrorMessage { get; set; }

        [MessagePackMember(1, Name = "err_name")]
        public string ErrorName { get; set; }

        [MessagePackMember(2, Name = "stack_trace")]
        public string StackTrace { get; set; }
    }

    public class Ping : IMessageData
    {
        [MessagePackMember(0, Name = "pong")]
        public bool Pong { get; set; }
    }

    public class Message
    {
        [MessagePackMember(0, Name = "data")]
        [MessagePackKnownType("call", typeof(Call))]
        [MessagePackKnownType("response", typeof(Response))]
        [MessagePackKnownType("error", typeof(Error))]
        [MessagePackKnownType("ping", typeof(Ping))]
        public IMessageData Data { get; set; }

        [MessagePackMember(1, Name = "msg_id")]
        public ulong ID { get; set; }
    }

    public class PipeEventEmitter : IDisposable
    {
        private readonly BinaryWriter bw;
        private int currentCache;
        private readonly List<Dictionary<string, object>>[] eventCaches;
        private ulong id;
        private readonly NamedPipeStream pipeStream;
        private bool waiterRunning;
        private readonly AutoResetEvent waitForConnectionEvent;
        private readonly Thread waitForConnectionThread;
        private uint waitThreadId;

        private readonly object stateLock = new object();
        private volatile bool isWaiting;

        public bool IsConnected { get; private set; }
        public event EventHandler ConnectionLost;

        public PipeEventEmitter(string name)
        {
            pipeStream = NamedPipeStream.Create(name, NamedPipeStream.PipeDirection.InOut, NamedPipeStream.PipeWriteMode.Byte, NamedPipeStream.PipeReadMode.Byte, "D:(A;OICI;GA;;;WD)");
            bw = new BinaryWriter(pipeStream);
            eventCaches = new List<Dictionary<string, object>>[2];
            eventCaches[0] = new List<Dictionary<string, object>>();
            eventCaches[1] = new List<Dictionary<string, object>>();
            waitForConnectionEvent = new AutoResetEvent(false);
            waitForConnectionThread = new Thread(RunWaitForConnection);
            waitForConnectionThread.IsBackground = true;
            waiterRunning = true;
            waitForConnectionThread.Start();
            IsConnected = false;
            WaitForConnection();
        }

        public void Dispose()
        {
            try
            {
                waiterRunning = false;
                if (IsConnected)
                {
                    pipeStream.Disconnect();
                    IsConnected = false;
                }
                if (waitThreadId != 0)
                {
                    ThreadHelpers.CancelSynchronousIo(waitThreadId);
                    waitForConnectionThread.Join(1000);
                    waitThreadId = 0u;
                }
                pipeStream.Close();
            }
            catch (Exception) { }
        }

        public void WaitForConnection()
        {
            lock (stateLock)
            {
                if (!IsConnected && !isWaiting)
                {
                    waitForConnectionEvent.Set();
                }
            }
        }

        public void ResetAndWait()
        {
            bool shouldDisconnect = false;
            lock (stateLock)
            {
                if (IsConnected && !isWaiting)
                {
                    IsConnected = false;
                    shouldDisconnect = true;
                }
                else if (!IsConnected && !isWaiting)
                {
                    waitForConnectionEvent.Set();
                }
            }
            if (shouldDisconnect)
            {
                try { pipeStream.Disconnect(); } catch (Exception) { }
                lock (stateLock)
                {
                    if (!IsConnected && !isWaiting)
                    {
                        waitForConnectionEvent.Set();
                    }
                }
            }
        }

        public void AddEvent(string name, Dictionary<string, object> args)
        {
            Dictionary<string, object> ev = new Dictionary<string, object>();
            ev["event_name"] = name;
            ev["args"] = args;
            lock (eventCaches)
            {
                eventCaches[currentCache].Add(ev);
            }
        }

        public void Disconnect()
        {
            bool shouldDisconnect = false;
            lock (stateLock)
            {
                if (IsConnected && !isWaiting)
                {
                    IsConnected = false;
                    shouldDisconnect = true;
                }
            }
            if (shouldDisconnect)
            {
                try { pipeStream.Disconnect(); } catch (Exception) { }
            }
        }

        public void EmitEvents()
        {
            if (!IsConnected) return;
            List<Dictionary<string, object>> batch;
            lock (eventCaches)
            {
                if (eventCaches[currentCache].Count == 0) return;
                int num = currentCache;
                currentCache = 1 - currentCache;
                batch = new List<Dictionary<string, object>>(eventCaches[num]);
                eventCaches[num].Clear();
            }

            byte[] payload = SerializerUtils.Serialize(new Message
            {
                ID = id++,
                Data = new Call
                {
                    Method = "emit",
                    Args = new List<object> { batch.ToArray() }
                }
            });
            try
            {
                bw.Write((uint)payload.Length);
                bw.Write(payload);
            }
            catch (Exception)
            {
                try { pipeStream.Disconnect(); } catch (Exception) { }
                IsConnected = false;
                EventHandler h = ConnectionLost;
                if (h != null) h(this, EventArgs.Empty);
            }
        }

        private void RunWaitForConnection()
        {
            waitThreadId = ThreadHelpers.GetCurrentThreadId();
            while (waiterRunning)
            {
                waitForConnectionEvent.WaitOne();
                if (!waiterRunning) break;
                lock (stateLock)
                {
                    if (IsConnected) continue;
                    isWaiting = true;
                }
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "EventEmitter: Waiting for connection");
                try
                {
                    if (pipeStream.WaitForConnection())
                    {
                        lock (stateLock)
                        {
                            IsConnected = true;
                            isWaiting = false;
                        }
                        COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "EventEmitter: Connected!");
                    }
                    else
                    {
                        lock (stateLock) { isWaiting = false; }
                    }
                }
                catch (Exception ex)
                {
                    lock (stateLock)
                    {
                        isWaiting = false;
                        IsConnected = false;
                    }
                    COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "EventEmitter: Wait ended: " + ex.Message);
                    waiterRunning = false;
                    break;
                }
            }
        }
    }

    public class PipeService<T> : IDisposable where T : COM3D2.MaidFiddler.Core.Service.Service
    {
        private struct MethodData
        {
            public MethodInfo method;
            public ParameterInfo[] parameters;
            public int NeededParameterCount;
        }

        private ulong currentID;
        private uint loopThreadId;
        private readonly Thread messageThread;
        private readonly NamedPipeStream pipeStream;
        private bool running;
        private readonly T service;

        public bool IsConnected { get; private set; }
        private Dictionary<string, MethodData> Methods { get; set; }
        public event EventHandler ConnectionLost;

        public PipeService(T service, string name)
        {
            this.service = service;
            pipeStream = NamedPipeStream.Create(name, NamedPipeStream.PipeDirection.InOut, NamedPipeStream.PipeWriteMode.Byte, NamedPipeStream.PipeReadMode.Byte, "D:(A;OICI;GA;;;WD)");
            messageThread = new Thread(RunInternal);
            messageThread.IsBackground = true;
            Methods = new Dictionary<string, MethodData>();
            InitService();
        }

        public void Dispose()
        {
            service.Dispose();
            if (IsConnected)
            {
                try { pipeStream.Disconnect(); } catch (Exception) { }
            }
            Stop();
            pipeStream.Close();
        }

        public void Run()
        {
            if (!running)
            {
                running = true;
                messageThread.Start();
            }
        }

        public void Stop()
        {
            if (running)
            {
                running = false;
                ThreadHelpers.CancelSynchronousIo(loopThreadId);
                messageThread.Join(1000);
            }
        }

        private void AddMethod(MethodInfo methodInfo)
        {
            if (methodInfo.ContainsGenericParameters) return;
            ParameterInfo[] ps = methodInfo.GetParameters();
            MethodData md = new MethodData
            {
                method = methodInfo,
                parameters = ps,
                NeededParameterCount = ps.Count(delegate(ParameterInfo p) { return !p.IsOptional; })
            };
            int num = 0;
            string key;
            do
            {
                key = methodInfo.Name + (num == 0 ? string.Empty : "_" + num);
                num++;
            }
            while (Methods.ContainsKey(key));
            Methods.Add(key, md);
        }

        private object Invoke(string methodName, object[] args)
        {
            MethodData md;
            if (!Methods.TryGetValue(methodName, out md))
                throw new MissingMethodException("The service does not provide " + methodName + "().");
            if (args.Length < md.NeededParameterCount || args.Length > md.parameters.Length)
                throw new ArgumentException(methodName + "() wrong arg count: " + args.Length);

            for (int i = 0; i < args.Length; i++)
            {
                Type pt = md.parameters[i].ParameterType;
                if (args[i] == null)
                {
                    if (pt.IsValueType && Nullable.GetUnderlyingType(pt) == null)
                        throw new ArgumentException("Argument #" + i + " cannot be null for " + pt.FullName);
                    continue;
                }
                Type at = args[i].GetType();
                if (!pt.IsAssignableFrom(at))
                {
                    if (pt.IsPrimitive && at.IsPrimitive)
                    {
                        args[i] = Convert.ChangeType(args[i], pt);
                    }
                    else
                    {
                        throw new ArgumentException("Argument #" + i + " is of type " + at.FullName + " but should be " + pt.FullName);
                    }
                }
            }

            object[] invokeArgs = args;
            if (args.Length < md.parameters.Length)
            {
                invokeArgs = new object[md.parameters.Length];
                for (int j = 0; j < invokeArgs.Length; j++)
                    invokeArgs[j] = j < args.Length ? args[j] : md.parameters[j].DefaultValue;
            }

            object target = md.method.IsStatic ? null : (object)service;
            object result = null;
            service.exec.RunSync(delegate
            {
                try
                {
                    result = md.method.Invoke(target, invokeArgs);
                    if (md.method.ReturnType == typeof(void)) result = true;
                }
                catch (TargetInvocationException ex)
                {
                    throw ex.InnerException ?? ex;
                }
            });
            return result;
        }

        private void InitService()
        {
            foreach (MethodInfo m in typeof(T).GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public))
            {
                if (m.DeclaringType != typeof(object))
                    AddMethod(m);
            }
        }

        private void RunInternal()
        {
            loopThreadId = ThreadHelpers.GetCurrentThreadId();
            BinaryWriter writer = new BinaryWriter(pipeStream);
            BinaryReader reader = new BinaryReader(pipeStream);
            while (running)
            {
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Waiting for connection");
                try
                {
                    if (!pipeStream.WaitForConnection())
                    {
                        continue;
                    }
                }
                catch (Exception ex)
                {
                    COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Wait ended: " + ex.Message);
                    break;
                }

                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Connected!");
                IsConnected = true;

                while (running)
                {
                    try
                    {
                        int count = (int)reader.ReadUInt32();
                        byte[] data = reader.ReadBytes(count);
                        if (data.Length < count)
                            throw new EndOfStreamException("Short read on pipe");

                        Message message;
                        try
                        {
                            message = SerializerUtils.Deserialize(data);
                            currentID = message.ID;
                        }
                        catch (Exception ex)
                        {
                            Error(ex, writer, 1uL);
                            continue;
                        }

                        Call call = message.Data as Call;
                        if (call != null)
                        {
                            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Call " + call.Method);
                            try
                            {
                                object result = Invoke(call.Method, ArgumentUnpacker.Unpack(call.Args));
                                byte[] payload = SerializerUtils.Serialize(new Message
                                {
                                    ID = currentID,
                                    Data = new Response { Result = result }
                                });
                                writer.Write((uint)payload.Length);
                                writer.Write(payload);
                            }
                            catch (Exception ex)
                            {
                                Error(ex, writer, 0uL);
                            }
                        }
                        else if (message.Data is Ping)
                        {
                            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Ping -> Pong");
                            byte[] payload = SerializerUtils.Serialize(new Message
                            {
                                ID = 0uL,
                                Data = new Ping { Pong = true }
                            });
                            writer.Write((uint)payload.Length);
                            writer.Write(payload);
                        }
                        else
                        {
                            Error(new Exception("Only calls are supported by a server!"), writer, 0uL);
                        }
                    }
                    catch (EndOfStreamException)
                    {
                        COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "PipeService: Client disconnected.");
                        try { pipeStream.Disconnect(); } catch (Exception) { }
                        IsConnected = false;
                        EventHandler h = ConnectionLost;
                        if (h != null) h(this, EventArgs.Empty);
                        break;
                    }
                    catch (Exception ex)
                    {
                        COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Error, "PipeService loop error: " + ex.Message);
                        try { pipeStream.Disconnect(); } catch (Exception) { }
                        IsConnected = false;
                        EventHandler h = ConnectionLost;
                        if (h != null) h(this, EventArgs.Empty);
                        break;
                    }
                }
            }
        }

        private void Error(Exception e, BinaryWriter writer, ulong increment)
        {
            currentID += increment;
            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Error, "Remote error: " + e);
            byte[] payload = SerializerUtils.Serialize(new Message
            {
                ID = currentID,
                Data = new Error
                {
                    ErrorName = e.GetType().FullName,
                    ErrorMessage = e.Message,
                    StackTrace = e.StackTrace
                }
            });
            writer.Write((uint)payload.Length);
            writer.Write(payload);
        }
    }
}

namespace COM3D2.MaidFiddler.Core.IPC.Util
{
    public static class ArgumentUnpacker
    {
        public static object Unpack(MessagePackObject obj)
        {
            if (obj.IsNil) return null;
            if (obj.IsList) return Unpack(obj.AsList());
            if (obj.IsMap)
            {
                return obj.AsDictionary().ToDictionary(
                    delegate(KeyValuePair<MessagePackObject, MessagePackObject> k) { return k.Key.ToString(); },
                    delegate(KeyValuePair<MessagePackObject, MessagePackObject> k) { return Unpack(k.Value); });
            }
            return obj.ToObject();
        }

        public static object[] Unpack(IList<object> list)
        {
            if (list == null) return new object[0];
            object[] arr = new object[list.Count];
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] == null) arr[i] = null;
                else if (list[i] is MessagePackObject) arr[i] = Unpack((MessagePackObject)list[i]);
                else arr[i] = list[i];
            }
            return arr;
        }

        public static object[] Unpack(IList<MessagePackObject> list)
        {
            if (list == null) return new object[0];
            object[] arr = new object[list.Count];
            for (int i = 0; i < list.Count; i++) arr[i] = Unpack(list[i]);
            return arr;
        }
    }

    public static class ThreadHelpers
    {
        private const int GENERIC_WRITE = 1073741824;

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint GetCurrentThreadId();

        public static bool CancelSynchronousIo(uint threadId)
        {
            if (threadId == 0) return false;
            IntPtr h = OpenThread(GENERIC_WRITE, false, threadId);
            if (h == IntPtr.Zero) return false;
            bool res = CancelSynchronousIo(h);
            CloseHandle(h);
            return res;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenThread(uint desiredAccess, bool inheritHandle, uint threadId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CancelSynchronousIo(IntPtr threadHandle);
    }

    public static class SerializerUtils
    {
        private static readonly MessagePackSerializer<Message> serializer;

        static SerializerUtils()
        {
            SerializationContext.Default.SerializationMethod = SerializationMethod.Map;
            serializer = MessagePackSerializer.Get<Message>();
        }

        public static byte[] Serialize(Message msg)
        {
            return serializer.PackSingleObject(msg);
        }

        public static Message Deserialize(byte[] data)
        {
            return serializer.UnpackSingleObject(data);
        }
    }
}

namespace COM3D2.MaidFiddler.Core.Hooks
{
    public class MaidChangeEventArgs : EventArgs { public Maid Maid { get; internal set; } }
    public class DeserializeEventArgs : EventArgs { public bool Success { get; internal set; } }
    public class MaidStatusChangeEventArgs : EventArgs
    {
        public bool HasValue { get; internal set; }
        public string PropertyName { get; internal set; }
        public MaidStatus.Status Status { get; internal set; }
        public object Value { get; internal set; }
    }
    public class MaidEventArgs : EventArgs { public Maid Maid { get; internal set; } }
    public class MaidStatusSetEventArgs : EventArgs
    {
        public bool Block { get; set; }
        public Maid Maid { get; internal set; }
        public string PropertyName { get; internal set; }
    }
    public class PropFeatureChangeEventArgs : EventArgs
    {
        public int ID { get; internal set; }
        public Maid Maid { get; internal set; }
        public bool Selected { get; internal set; }
        public string Type { get; internal set; }
    }
    public class WorkDataChangeEventArgs : EventArgs
    {
        public int ID { get; internal set; }
        public int Level { get; internal set; }
        public Maid Maid { get; internal set; }
        public uint PlayCount { get; internal set; }
    }
    public class OldMaidDeserializedEventArgs : EventArgs
    {
        public Maid Maid { get; internal set; }
        public string OldGuid { get; internal set; }
    }
    public class PlayerStatusChangeArgs : EventArgs
    {
        public bool Locked { get; set; }
        public string Status { get; internal set; }
    }
    public class YotogiSkillEventArgs : EventArgs
    {
        public string Event { get; internal set; }
        public Maid Maid { get; internal set; }
        public int SkillId { get; internal set; }
    }

    public static class CharacterMgrHooks
    {
        public static event EventHandler<MaidChangeEventArgs> MaidBanished;
        public static event EventHandler<MaidChangeEventArgs> MaidAdded;

        public static void OnCharacterBanished(Maid maid, bool isMan)
        {
            if (!isMan && MaidBanished != null)
                MaidBanished(null, new MaidChangeEventArgs { Maid = maid });
        }

        public static void OnCharacterAdded(Maid maid, bool isMan, bool isNpc)
        {
            if (!(isMan || isNpc) && maid != null && MaidAdded != null)
                MaidAdded(null, new MaidChangeEventArgs { Maid = maid });
        }
    }

    public static class GameMainHooks
    {
        public static bool IsDeserializing { get; private set; }
        public static event EventHandler DeserializeStarting;
        public static event EventHandler<DeserializeEventArgs> DeserializeEnded;

        public static void OnPreDeserialize()
        {
            IsDeserializing = true;
            if (DeserializeStarting != null) DeserializeStarting(null, EventArgs.Empty);
        }

        public static void OnPostDeserialize(bool success)
        {
            IsDeserializing = false;
            if (DeserializeEnded != null) DeserializeEnded(null, new DeserializeEventArgs { Success = success });
        }
    }

    public static class MaidStatusHooks
    {
        public static event EventHandler<MaidStatusSetEventArgs> ProprtyShouldChange;
        public static event EventHandler<MaidStatusChangeEventArgs> PropertyChanged;
        public static event EventHandler<MaidEventArgs> ThumbnailChanged;
        public static event EventHandler<PropFeatureChangeEventArgs> PropFeatureChanged;
        public static event EventHandler<WorkDataChangeEventArgs> WorkDataChanged;
        public static event EventHandler<OldMaidDeserializedEventArgs> OldMaidDeserialized;

        public static bool ShouldBlockSet(string propName, MaidStatus.Status status)
        {
            MaidStatusSetEventArgs args = new MaidStatusSetEventArgs { Maid = status.maid, PropertyName = propName };
            if (ProprtyShouldChange != null) ProprtyShouldChange(null, args);
            return args.Block;
        }

        public static void NotifyPropertySet(string propName, MaidStatus.Status status)
        {
            if (PropertyChanged != null) PropertyChanged(null, new MaidStatusChangeEventArgs { Status = status, PropertyName = propName });
        }

        public static void NotifyOldMaidDeserialized(Maid maid, string oldGuid)
        {
            if (OldMaidDeserialized != null) OldMaidDeserialized(null, new OldMaidDeserializedEventArgs { Maid = maid, OldGuid = oldGuid });
        }

        public static void NotifyThumbShot(Maid maid)
        {
            if (ThumbnailChanged != null) ThumbnailChanged(null, new MaidEventArgs { Maid = maid });
        }

        public static void NotifyFeature(MaidStatus.Status status, Feature.Data data, bool selected)
        {
            if (data != null && PropFeatureChanged != null)
                PropFeatureChanged(null, new PropFeatureChangeEventArgs { Selected = selected, ID = data.id, Maid = status.maid, Type = "feature" });
        }

        public static void NotifyPropensity(MaidStatus.Status status, Propensity.Data data, bool selected)
        {
            if (data != null && PropFeatureChanged != null)
                PropFeatureChanged(null, new PropFeatureChangeEventArgs { Selected = selected, ID = data.id, Maid = status.maid, Type = "propensity" });
        }

        public static void NotifyJobClassChange(MaidStatus.Status status)
        {
            if (status.selectedJobClass != null && status.selectedJobClass.data != null && PropertyChanged != null)
                PropertyChanged(null, new MaidStatusChangeEventArgs { Status = status, PropertyName = "current_job_class_id", HasValue = true, Value = status.selectedJobClass.data.id });
        }

        public static void NotifyYotogiClassChange(MaidStatus.Status status)
        {
            if (status.selectedYotogiClass != null && status.selectedYotogiClass.data != null && PropertyChanged != null)
                PropertyChanged(null, new MaidStatusChangeEventArgs { Status = status, PropertyName = "current_yotogi_class_id", HasValue = true, Value = status.selectedYotogiClass.data.id });
        }

        public static void NotifyPersonalSet(MaidStatus.Status status)
        {
            if (status.personal != null && PropertyChanged != null)
                PropertyChanged(null, new MaidStatusChangeEventArgs { Status = status, PropertyName = "personal", HasValue = true, Value = status.personal.id });
        }

        public static void NotifySeikeiken(MaidStatus.Status status)
        {
            if (PropertyChanged != null)
                PropertyChanged(null, new MaidStatusChangeEventArgs { Status = status, PropertyName = "cur_seikeiken", HasValue = true, Value = (int)status.seikeiken });
        }

        public static void NotifyWorkDataUpdate(MaidStatus.Status status, int id)
        {
            if (status.maid == null || WorkDataChanged == null) return;
            WorkData wd;
            if (status.workDatas.ContainsKey(id))
            {
                wd = status.workDatas[id];
                WorkDataChanged(null, new WorkDataChangeEventArgs { ID = id, Maid = status.maid, Level = wd.level, PlayCount = wd.playCount });
            }
        }
    }

    public static class MathUtilHooks
    {
        public static bool UnlockRange { get; set; }
    }

    public static class MiscHooks
    {
        public static bool EnableAllCommands { get; set; }
        public static bool EnableAllScenarios { get; set; }
        public static bool EnableAllScheduleItems { get; set; }
        public static bool EnableAllStagesVisible { get; set; }
        public static bool EnableYotogiSkills { get; set; }
        public static bool EnableAllDances { get; set; }
        public static bool DisplayNTRSkills { get; set; }
        public static bool EnableAllFreeModeItems { get; set; }

        public static event EventHandler DummySkillTreeCreationStart;
        public static event EventHandler DummySkillTreeCreationEnd;

        public static bool GetNTRLockPostfix(bool ntrLocked)
        {
            return !DisplayNTRSkills && ntrLocked;
        }

        internal static YotogiSkillSystem CreateDummySkillSystem(MaidStatus.Status status)
        {
            if (DummySkillTreeCreationStart != null) DummySkillTreeCreationStart(null, EventArgs.Empty);
            YotogiSkillSystem sys = new YotogiSkillSystem(status);
            if (Skill.skill_data_list != null)
            {
                for (int i = 0; i < Skill.skill_data_list.Length; i++)
                {
                    if (Skill.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Data> item in Skill.skill_data_list[i])
                    {
                        if (item.Value.IsExecPersonal(status.personal))
                        {
                            YotogiSkillData sd = sys.Get(item.Value.id) ?? sys.Add(item.Value);
                            if (sd != null)
                            {
                                ((IExperienceSystem)sd.expSystem).SetLevel(((IExperienceSystem)sd.expSystem).GetMaxLevel());
                                sd.playCount = 9999u;
                            }
                        }
                    }
                }
            }
            if (Skill.Old.skill_data_list != null)
            {
                for (int i = 0; i < Skill.Old.skill_data_list.Length; i++)
                {
                    if (Skill.Old.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Old.Data> item2 in Skill.Old.skill_data_list[i])
                    {
                        YotogiSkillData sd = sys.Get(item2.Value.id) ?? sys.Add(item2.Value);
                        if (sd != null)
                        {
                            ((IExperienceSystem)sd.expSystem).SetLevel(((IExperienceSystem)sd.expSystem).GetMaxLevel());
                            sd.playCount = 9999u;
                        }
                    }
                }
            }
            if (DummySkillTreeCreationEnd != null) DummySkillTreeCreationEnd(null, EventArgs.Empty);
            return sys;
        }
    }

    public static class PlayerStatusHooks
    {
        public static event EventHandler<PlayerStatusChangeArgs> ShouldPropertyChange;
        public static event EventHandler<PlayerStatusChangeArgs> PropertyChanged;

        public static bool ShouldBlockSet(string property)
        {
            PlayerStatusChangeArgs args = new PlayerStatusChangeArgs { Locked = false, Status = property };
            if (ShouldPropertyChange != null) ShouldPropertyChange(null, args);
            return args.Locked;
        }

        public static void NotifyPropertyChanged(string property)
        {
            if (PropertyChanged != null) PropertyChanged(null, new PlayerStatusChangeArgs { Status = property });
        }
    }

    public static class YotogiSkillHooks
    {
        public static event EventHandler<YotogiSkillEventArgs> SkillInfoChanged;

        public static void Notify(YotogiSkillSystem sys, string ev, int id)
        {
            if (sys != null && sys.status != null && sys.status.maid != null && SkillInfoChanged != null)
                SkillInfoChanged(null, new YotogiSkillEventArgs { Maid = sys.status.maid, Event = ev, SkillId = id });
        }
    }

    internal static class HarmonyPatchInstaller
    {
        private static int okCount;
        private static int failCount;

        private static MethodInfo H(string name)
        {
            return typeof(HarmonyPatchInstaller).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        }

        private static void SafePatch(Harmony harmony, MethodBase target, string prefix, string postfix, string transpiler)
        {
            if (target == null)
            {
                failCount++;
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Warning, "Patch target missing for " + (prefix ?? postfix ?? transpiler));
                return;
            }
            try
            {
                harmony.Patch(
                    target,
                    prefix != null ? new HarmonyMethod(H(prefix)) : null,
                    postfix != null ? new HarmonyMethod(H(postfix)) : null,
                    transpiler != null ? new HarmonyMethod(H(transpiler)) : null);
                okCount++;
            }
            catch (Exception ex)
            {
                failCount++;
                COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Warning, "Patch failed on " + target.DeclaringType.FullName + "." + target.Name + ": " + ex.Message);
            }
        }

        public static void InstallAll(Harmony harmony)
        {
            okCount = 0;
            failCount = 0;
            BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            BindingFlags stat = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            // 1. Safe getters fixes (COM3D2.5 flags_ still lacks TryGetValue!)
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("get_feeling", inst), "PrefixGetFeeling", null, null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("get_isScoutMaid", inst), "PrefixGetIsScoutMaid", null, null);

            // 2. MaidStatus.Status public setters
            foreach (MethodInfo m in typeof(MaidStatus.Status).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.Name.StartsWith("set_") && !m.IsAbstract)
                {
                    SafePatch(harmony, m, "PrefixMaidStatusSet", "PostfixMaidStatusSet", null);
                }
            }

            // 3. MaidStatus.Status & Maid events
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("AddFeature", new Type[] { typeof(Feature.Data) }), null, "PostfixAddFeature", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("RemoveFeature", new Type[] { typeof(Feature.Data) }), null, "PostfixRemoveFeature", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("AddPropensity", new Type[] { typeof(Propensity.Data) }), null, "PostfixAddPropensity", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("RemovePropensity", new Type[] { typeof(Propensity.Data) }), null, "PostfixRemovePropensity", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("ChangeJobClass", new Type[] { typeof(JobClass.Data) }), null, "PostfixJobClassChange", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("ChangeYotogiClass", new Type[] { typeof(YotogiClass.Data) }), null, "PostfixYotogiClassChange", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("SetPersonal", new Type[] { typeof(Personal.Data) }), null, "PostfixPersonalSet", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("SetSeikeikenBack", inst), null, "PostfixSeikeiken", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("SetSeikeikenFront", inst), null, "PostfixSeikeiken", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("SetWorkDataLevel", new Type[] { typeof(int), typeof(int) }), null, "PostfixWorkData", null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("AddWorkDataPlayCount", new Type[] { typeof(int), typeof(int) }), null, "PostfixWorkData", null);
            SafePatch(harmony, typeof(Maid).GetMethod("ThumShot", inst), null, "PostfixThumShot", null);
            MethodInfo oldDeser = typeof(Maid).GetMethod("DeserializeOldData", inst);
            SafePatch(harmony, oldDeser, "PrefixOldDataDeserialize", "PostfixOldDataDeserialize", null);

            // 4. CharacterMgr hooks
            SafePatch(harmony, typeof(CharacterMgr).GetMethod("AddStock", inst, null, new Type[] { typeof(bool), typeof(bool) }, null), null, "PostfixAddStock", null);
            SafePatch(harmony, typeof(CharacterMgr).GetMethod("BanishmentMaid", new Type[] { typeof(Maid), typeof(bool) }), "PrefixBanishmentMaid", null, null);

            // 5. GameMain.Deserialize
            SafePatch(harmony, typeof(GameMain).GetMethod("Deserialize", new Type[] { typeof(int), typeof(bool) }), "PrefixGameDeserialize", "PostfixGameDeserialize", null);

            // 6. MathUtilHooks (UnlockRange)
            SafePatch(harmony, typeof(wf.Math).GetMethod("RoundMinMax", new Type[] { typeof(int), typeof(int), typeof(int) }), "PrefixRoundMinMaxInt", null, null);
            SafePatch(harmony, typeof(wf.Math).GetMethod("RoundMinMax", new Type[] { typeof(long), typeof(long), typeof(long) }), "PrefixRoundMinMaxLong", null, null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("ConvertString", new Type[] { typeof(string), typeof(int) }), "PrefixConvertString", null, null);

            // 7. YotogiSkillSystem hooks
            SafePatch(harmony, typeof(YotogiSkillSystem).GetMethod("Add", new Type[] { typeof(Skill.Data) }), null, "PostfixSkillAdd", null);
            SafePatch(harmony, typeof(YotogiSkillSystem).GetMethod("Add", new Type[] { typeof(Skill.Old.Data) }), null, "PostfixSkillOldAdd", null);
            SafePatch(harmony, typeof(YotogiSkillSystem).GetMethod("Remove", new Type[] { typeof(int) }), null, "PostfixSkillRemove", null);

            // 8. PlayerStatus.Status public setters
            foreach (MethodInfo m in typeof(PlayerStatus.Status).GetMethods(BindingFlags.Instance | BindingFlags.Public))
            {
                if (m.Name.StartsWith("set_") && !m.IsAbstract)
                {
                    SafePatch(harmony, m, "PrefixPlayerStatusSet", "PostfixPlayerStatusSet", null);
                }
            }

            // 9. Misc unlock cheat hooks
            SafePatch(harmony, typeof(YotogiSkillListManager).GetMethod("CreateDatas", stat), "PrefixCreateDatas", null, null);
            SafePatch(harmony, typeof(YotogiSkillListManager).GetMethod("CreateDatasOld", stat), "PrefixCreateDatasOld", null, null);
            SafePatch(harmony, typeof(MaidStatus.Status).GetMethod("get_yotogiSkill", inst), "PrefixGetYotogiSkill", null, null);
            SafePatch(harmony, typeof(YotogiSkillSelectManager).GetMethod("Awake", inst), null, null, "TranspilerNtrCheck");
            SafePatch(harmony, typeof(YotogiOldSkillSelectManager).GetMethod("Awake", inst), null, null, "TranspilerNtrCheck");
            SafePatch(harmony, typeof(FreeSkillSelect).GetMethod("CreateCategory", inst), null, null, "TranspilerNtrCheck");
            SafePatch(harmony, typeof(Skill.Data).GetMethod("IsExecStage", inst), "PrefixIsExecStage", null, null);
            SafePatch(harmony, typeof(YotogiPlayManager).GetMethod("OnEnabledCommand", inst), "PrefixCheckCommandEnabled", null, null);
            SafePatch(harmony, typeof(ScenarioData).GetMethod("CheckPlayableCondition", inst, null, new Type[] { typeof(bool) }, null), "PrefixScenarioCheck", null, null);
            SafePatch(harmony, typeof(ScenarioData).GetMethod("get_IsPlayable", inst), "PrefixScenarioCheck", null, null);
            SafePatch(harmony, typeof(ScheduleAPI).GetMethod("WorkIdReset", stat), "PrefixWorkIdReset", null, null);
            SafePatch(harmony, typeof(ScheduleAPI).GetMethod("VisibleNightWork", stat), "PrefixToggleWork", null, null);
            SafePatch(harmony, typeof(ScheduleAPI).GetMethod("EnableNightWork", stat), "PrefixToggleWork", null, null);
            SafePatch(harmony, typeof(ScheduleAPI).GetMethod("EnableNoonWork", stat), "PrefixToggleWork", null, null);
            foreach (MethodInfo m in typeof(YotogiStage.Data).GetMethods(inst))
            {
                if (m.Name == "isYotogiPlayable")
                    SafePatch(harmony, m, "PrefixIsStagePlayable", null, null);
            }
            SafePatch(harmony, typeof(DanceSelect).GetMethod("get_m_AllRelease", inst), "PrefixAllDanceRelease", null, null);
            SafePatch(harmony, typeof(FreeModeItemEveryday).GetMethod("get_is_enabled", inst), "PrefixFreeModeEnabled", null, null);
            SafePatch(harmony, typeof(FreeModeItemEveryday).GetMethod("IsEnabledFlag", stat), "PrefixFreeModeEnabled", null, null);
            SafePatch(harmony, typeof(FreeModeItemVip).GetMethod("get_is_enabled", inst), "PrefixFreeModeEnabled", null, null);
            SafePatch(harmony, typeof(EmpireLifeModeManager).GetMethod("GetScenarioExecuteCount", inst), "PrefixLifeModeCount", null, null);
            SafePatch(harmony, typeof(SceneFreeModeSelectManager).GetMethod("Start", inst), null, "PostfixFreeModeStart", null);

            COM3D2.MaidFiddler.Core.Utils.Debugger.WriteLine(COM3D2.MaidFiddler.Core.Utils.LogLevel.Info, "Harmony patches installed: ok=" + okCount + ", skipped/failed=" + failCount);
        }

        // ---- Fixes (Harmony Prefix: return false = skip original, return true = run original) ----
        private static bool PrefixGetFeeling(Dictionary<string, int> ___flags_, ref Feeling __result)
        {
            int val;
            __result = (Feeling)((___flags_ != null && ___flags_.TryGetValue("__vr_feeling", out val)) ? val : 10);
            return false;
        }

        private static bool PrefixGetIsScoutMaid(Dictionary<string, int> ___flags_, ref bool __result)
        {
            int val;
            __result = ___flags_ != null && ___flags_.TryGetValue("__is_scout_maid", out val) && val == 1;
            return false;
        }

        // ---- MaidStatus.Status ----
        private static bool PrefixMaidStatusSet(MethodBase __originalMethod, MaidStatus.Status __instance)
        {
            string propName = __originalMethod.Name.Substring(4);
            return !MaidStatusHooks.ShouldBlockSet(propName, __instance);
        }

        private static void PostfixMaidStatusSet(MethodBase __originalMethod, MaidStatus.Status __instance)
        {
            MaidStatusHooks.NotifyPropertySet(__originalMethod.Name.Substring(4), __instance);
        }

        private static void PostfixAddFeature(MaidStatus.Status __instance, Feature.Data __0) { MaidStatusHooks.NotifyFeature(__instance, __0, true); }
        private static void PostfixRemoveFeature(MaidStatus.Status __instance, Feature.Data __0) { MaidStatusHooks.NotifyFeature(__instance, __0, false); }
        private static void PostfixAddPropensity(MaidStatus.Status __instance, Propensity.Data __0) { MaidStatusHooks.NotifyPropensity(__instance, __0, true); }
        private static void PostfixRemovePropensity(MaidStatus.Status __instance, Propensity.Data __0) { MaidStatusHooks.NotifyPropensity(__instance, __0, false); }
        private static void PostfixJobClassChange(MaidStatus.Status __instance) { MaidStatusHooks.NotifyJobClassChange(__instance); }
        private static void PostfixYotogiClassChange(MaidStatus.Status __instance) { MaidStatusHooks.NotifyYotogiClassChange(__instance); }
        private static void PostfixPersonalSet(MaidStatus.Status __instance) { MaidStatusHooks.NotifyPersonalSet(__instance); }
        private static void PostfixSeikeiken(MaidStatus.Status __instance) { MaidStatusHooks.NotifySeikeiken(__instance); }
        private static void PostfixWorkData(MaidStatus.Status __instance, int __0) { MaidStatusHooks.NotifyWorkDataUpdate(__instance, __0); }
        private static void PostfixThumShot(Maid __instance) { MaidStatusHooks.NotifyThumbShot(__instance); }

        private static void PrefixOldDataDeserialize(Maid __instance, out string __state)
        {
            __state = __instance != null && __instance.status != null ? __instance.status.guid : null;
        }

        private static void PostfixOldDataDeserialize(Maid __instance, string __state)
        {
            if (__state != null) MaidStatusHooks.NotifyOldMaidDeserialized(__instance, __state);
        }

        // ---- CharacterMgr & GameMain ----
        private static void PostfixAddStock(Maid __result, bool __0, bool __1)
        {
            if (__result != null) CharacterMgrHooks.OnCharacterAdded(__result, __0, __1);
        }

        private static void PrefixBanishmentMaid(Maid __0, bool __1)
        {
            if (__0 != null) CharacterMgrHooks.OnCharacterBanished(__0, __1);
        }

        private static void PrefixGameDeserialize() { GameMainHooks.OnPreDeserialize(); }
        private static void PostfixGameDeserialize(bool __result) { GameMainHooks.OnPostDeserialize(__result); }

        // ---- MathUtilHooks (inverted boolean for Harmony Prefix) ----
        private static bool PrefixRoundMinMaxInt(int __0, ref int __result)
        {
            if (!MathUtilHooks.UnlockRange) return true;
            __result = __0;
            return false;
        }

        private static bool PrefixRoundMinMaxLong(long __0, ref long __result)
        {
            if (!MathUtilHooks.UnlockRange) return true;
            __result = __0;
            return false;
        }

        private static bool PrefixConvertString(string __0, ref string __result)
        {
            if (!MathUtilHooks.UnlockRange) return true;
            __result = __0;
            return false;
        }

        // ---- YotogiSkillSystem ----
        private static void PostfixSkillAdd(YotogiSkillSystem __instance, Skill.Data __0) { if (__0 != null) YotogiSkillHooks.Notify(__instance, "add", __0.id); }
        private static void PostfixSkillOldAdd(YotogiSkillSystem __instance, Skill.Old.Data __0) { if (__0 != null) YotogiSkillHooks.Notify(__instance, "add", __0.id); }
        private static void PostfixSkillRemove(YotogiSkillSystem __instance, int __0) { YotogiSkillHooks.Notify(__instance, "remove", __0); }

        // ---- PlayerStatus.Status ----
        private static bool PrefixPlayerStatusSet(MethodBase __originalMethod)
        {
            return !PlayerStatusHooks.ShouldBlockSet(__originalMethod.Name.Substring(4));
        }

        private static void PostfixPlayerStatusSet(MethodBase __originalMethod)
        {
            PlayerStatusHooks.NotifyPropertyChanged(__originalMethod.Name.Substring(4));
        }

        // ---- MiscHooks (inverted booleans for Harmony Prefix) ----
        private static bool PrefixGetYotogiSkill(MaidStatus.Status __instance, ref YotogiSkillSystem __result)
        {
            if (!MiscHooks.EnableYotogiSkills || GameMainHooks.IsDeserializing) return true;
            __result = MiscHooks.CreateDummySkillSystem(__instance);
            return false;
        }

        private static bool PrefixCreateDatas(
            MaidStatus.Status __0, bool __1, Skill.Data.SpecialConditionType __2,
            ref Dictionary<int, YotogiSkillListManager.Data> __result)
        {
            if (!MiscHooks.EnableYotogiSkills) return true;
            Dictionary<int, YotogiSkillListManager.Data> res = new Dictionary<int, YotogiSkillListManager.Data>();
            YotogiSkillSystem sys = MiscHooks.CreateDummySkillSystem(__0);
            if (Skill.skill_data_list != null)
            {
                for (int i = 0; i < Skill.skill_data_list.Length; i++)
                {
                    if (Skill.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Data> item in Skill.skill_data_list[i])
                    {
                        Skill.Data val = item.Value;
                        if (val.IsExecPersonal(__0.personal) && (!__1 || val.specialConditionType == __2))
                        {
                            YotogiSkillData sd = sys.Get(val.id);
                            if (sd == null)
                            {
                                sd = new YotogiSkillData { data = val, oldData = val.oldData };
                                sd.expSystem.SetExreienceList(new List<int>(val.skill_exp_table));
                            }
                            res[val.id] = new YotogiSkillListManager.Data
                            {
                                skillData = val,
                                conditionDatas = new KeyValuePair<string[], bool>[0],
                                maidStatusSkillData = sd
                            };
                        }
                    }
                }
            }
            __result = res;
            return false;
        }

        private static bool PrefixCreateDatasOld(
            MaidStatus.Status __0,
            ref Dictionary<int, YotogiSkillListManager.Data> __result)
        {
            if (!MiscHooks.EnableYotogiSkills) return true;
            Dictionary<int, YotogiSkillListManager.Data> res = new Dictionary<int, YotogiSkillListManager.Data>();
            YotogiSkillSystem sys = MiscHooks.CreateDummySkillSystem(__0);
            if (Skill.Old.skill_data_list != null)
            {
                for (int i = 0; i < Skill.Old.skill_data_list.Length; i++)
                {
                    if (Skill.Old.skill_data_list[i] == null) continue;
                    foreach (KeyValuePair<int, Skill.Old.Data> item in Skill.Old.skill_data_list[i])
                    {
                        Skill.Old.Data val = item.Value;
                        YotogiSkillData sd = sys.Get(val.id);
                        if (sd == null)
                        {
                            sd = new YotogiSkillData { oldData = val };
                            sd.expSystem.SetExreienceList(new List<int>(val.skill_exp_table));
                        }
                        res[val.id] = new YotogiSkillListManager.Data
                        {
                            skillDataOld = val,
                            conditionDatas = new KeyValuePair<string[], bool>[0],
                            maidStatusSkillData = sd
                        };
                    }
                }
            }
            __result = res;
            return false;
        }

        private static IEnumerable<CodeInstruction> TranspilerNtrCheck(IEnumerable<CodeInstruction> instructions)
        {
            MethodInfo hook = typeof(MiscHooks).GetMethod("GetNTRLockPostfix", BindingFlags.Static | BindingFlags.Public);
            foreach (CodeInstruction ci in instructions)
            {
                yield return ci;
                MethodInfo mi = ci.operand as MethodInfo;
                if (ci.opcode == System.Reflection.Emit.OpCodes.Callvirt && mi != null && mi.Name == "get_lockNTRPlay")
                {
                    yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call, hook);
                }
            }
        }

        private static bool PrefixIsExecStage(ref bool __result)
        {
            if (!MiscHooks.EnableYotogiSkills) return true;
            __result = true;
            return false;
        }

        private static bool PrefixCheckCommandEnabled(ref bool __result)
        {
            if (!MiscHooks.EnableAllCommands) return true;
            __result = true;
            return false;
        }

        private static bool PrefixScenarioCheck(ref List<Maid> ___m_EventMaid, ref bool __result)
        {
            if (!MiscHooks.EnableAllScenarios) return true;
            __result = true;
            if (___m_EventMaid != null)
            {
                ___m_EventMaid.Clear();
                ___m_EventMaid.AddRange(GameMain.Instance.CharacterMgr.GetStockMaidList());
            }
            return false;
        }

        private static bool PrefixWorkIdReset() { return !MiscHooks.EnableAllScheduleItems; }

        private static bool PrefixToggleWork(ref bool __result)
        {
            if (!MiscHooks.EnableAllScheduleItems && !(MiscHooks.EnableAllFreeModeItems && SceneFreeModeSelectManager.IsFreeMode))
                return true;
            __result = true;
            return false;
        }

        private static bool PrefixIsStagePlayable(ref bool __result)
        {
            if (!MiscHooks.EnableAllStagesVisible) return true;
            __result = true;
            return false;
        }

        private static bool PrefixAllDanceRelease(ref bool __result)
        {
            if (!MiscHooks.EnableAllDances) return true;
            __result = true;
            return false;
        }

        private static bool PrefixFreeModeEnabled(ref bool __result)
        {
            if (!MiscHooks.EnableAllFreeModeItems) return true;
            __result = true;
            return false;
        }

        private static bool PrefixLifeModeCount(ref int __result)
        {
            if (!MiscHooks.EnableAllFreeModeItems) return true;
            __result = 9999;
            return false;
        }

        private static void PostfixFreeModeStart(SceneFreeModeSelectManager __instance)
        {
            if (!MiscHooks.EnableAllFreeModeItems || __instance == null) return;
            try
            {
                GameObject btn = UTY.GetChildObject(__instance.gameObject.transform.parent.gameObject, "MenuSelect/Menu/FreeModeMenuButton/夜伽", false);
                if (btn != null)
                {
                    btn.SetActive(true);
                    UIButton uiBtn = btn.GetComponent<UIButton>();
                    if (uiBtn != null) uiBtn.isEnabled = true;
                }
            }
            catch (Exception) { }
        }
    }
}

