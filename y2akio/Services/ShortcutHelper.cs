using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Threading;

namespace y2akio.Services;

/// <summary>
/// Creates a Start-menu shortcut carrying an AppUserModelID. Windows only displays toasts for
/// unpackaged apps that have such a shortcut (registry AUMID alone is not enough).
/// <para>Uses source-generated COM: trimmed (Release) builds have the runtime's built-in COM support switched off.</para>
/// </summary>
internal static partial class ShortcutHelper
{
    private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");
    private static readonly PropertyKey AppUserModelIdKey = new() { FormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };
    private const uint InProcessServer = 1;
    private const ushort VtLpwstr = 31;

    /// <summary>Writes the shortcut. Blocks; callable from any thread (the shell object wants a thread of its own kind).</summary>
    public static void Create(string shortcutPath, string targetPath, string appUserModelId)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { CreateCore(shortcutPath, targetPath, appUserModelId); }
            catch (Exception ex) { error = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (error is not null) throw new IOException($"Could not create the shortcut: {error.Message}", error);
    }

    private static void CreateCore(string shortcutPath, string targetPath, string appUserModelId)
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(ShellLinkClsid, IntPtr.Zero, InProcessServer, typeof(IShellLinkW).GUID, out var link));
        link.SetPath(targetPath);
        link.SetWorkingDirectory(Path.GetDirectoryName(targetPath) ?? "");
        link.SetIconLocation(targetPath, 0);

        // Set System.AppUserModel.ID on the .lnk so the shell associates toasts with us.
        // Must happen before Save or the property is lost.
        var text = Marshal.StringToCoTaskMemUni(appUserModelId);
        try
        {
            var properties = (IPropertyStore)link;
            properties.SetValue(AppUserModelIdKey, new PropVariant { Type = VtLpwstr, Pointer = text });
            properties.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(text);
        }
        ((IPersistFile)link).Save(shortcutPath, true);
    }

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellLinkW instance);

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropertyKey
    {
        public Guid FormatId;
        public uint Id;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Pointer; // union head; VT_LPWSTR reads this
        public IntPtr UnionRest;
    }

    // Methods that are not called only hold their place in the interface.
    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    internal partial interface IShellLinkW
    {
        void GetPath(IntPtr file, int length, IntPtr findData, int flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int length);
        void SetDescription(string name);
        void GetWorkingDirectory(IntPtr directory, int length);
        void SetWorkingDirectory(string directory);
        void GetArguments(IntPtr arguments, int length);
        void SetArguments(string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation(IntPtr path, int length, out int index);
        void SetIconLocation(string path, int index);
        void SetRelativePath(string path, int reserved);
        void Resolve(IntPtr window, int flags);
        void SetPath(string file);
    }

    [GeneratedComInterface(StringMarshalling = StringMarshalling.Utf16)]
    [Guid("0000010B-0000-0000-C000-000000000046")]
    internal partial interface IPersistFile
    {
        void GetClassID(out Guid classId);
        [PreserveSig] int IsDirty();
        void Load(string file, int mode);
        void Save(string file, [MarshalAs(UnmanagedType.Bool)] bool remember);
        void SaveCompleted(string file);
        void GetCurFile(out IntPtr file);
    }

    [GeneratedComInterface]
    [Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
    internal partial interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropVariant value);
        void SetValue(in PropertyKey key, in PropVariant value);
        void Commit();
    }
}
