using System.Runtime.InteropServices;

namespace FinderForWindows.Integration;

/// <summary>
/// The standard Windows Open/Save/Select Folder dialogs (IFileOpenDialog / IFileSaveDialog), used as the fallback when
/// Finder can't be used. Runs on its own STA thread, owned by and modal to the given window.
/// </summary>
public static class NativeFileDialog
{
    public static Task<PickerResult> ShowAsync(PickerKind kind, PickerRequest request)
    {
        var tcs = new TaskCompletionSource<PickerResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { tcs.TrySetResult(Show(kind, request)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }) { IsBackground = true, Name = "Native file dialog" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private const uint FOS_OVERWRITEPROMPT = 0x2, FOS_PICKFOLDERS = 0x20, FOS_FORCEFILESYSTEM = 0x40,
        FOS_ALLOWMULTISELECT = 0x200, FOS_PATHMUSTEXIST = 0x800, FOS_FILEMUSTEXIST = 0x1000;
    private const int ERROR_CANCELLED_HR = unchecked((int)0x800704C7);

    private static PickerResult Show(PickerKind kind, PickerRequest r)
    {
        var dialog = kind == PickerKind.Save
            ? (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("C0B4E2F3-BA21-4773-8DBA-335EC946EB8B"))!)!
            : (IFileDialog)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7"))!)!;
        try
        {
            dialog.GetOptions(out var options);
            options |= FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST;
            switch (kind)
            {
                case PickerKind.Open:
                    options |= FOS_FILEMUSTEXIST;
                    if (r is OpenFileRequest { AllowMultiple: true }) options |= FOS_ALLOWMULTISELECT;
                    break;
                case PickerKind.Save:
                    if (r is not SaveFileRequest { OverwritePrompt: false }) options |= FOS_OVERWRITEPROMPT;
                    break;
                case PickerKind.Folder:
                    options |= FOS_PICKFOLDERS;
                    break;
            }
            dialog.SetOptions(options);
            dialog.SetTitle(r.Title ?? PickerRules.DefaultTitle(kind));
            if (!string.IsNullOrEmpty(r.ConfirmLabel)) dialog.SetOkButtonLabel(r.ConfirmLabel);
            var filters = kind == PickerKind.Folder ? new List<FileTypeFilter>() : r.Filters ?? new List<FileTypeFilter>();
            if (filters.Count > 0)
            {
                var specs = filters.Select(f => new COMDLG_FILTERSPEC
                {
                    pszName = f.Name,
                    pszSpec = f.AllowsAll ? "*.*" : string.Join(";", f.Extensions.Select(e => "*." + e)),
                }).ToArray();
                dialog.SetFileTypes((uint)specs.Length, specs);
                dialog.SetFileTypeIndex((uint)r.FilterIndex + 1); // 1-based
            }
            if (r is SaveFileRequest save)
            {
                dialog.SetFileName(PickerRules.DefaultSaveName(save));
                var ext = save.DefaultExtension?.TrimStart('.') ?? filters.ElementAtOrDefault(r.FilterIndex)?.Extensions.FirstOrDefault(e => e != "*");
                if (!string.IsNullOrEmpty(ext)) dialog.SetDefaultExtension(ext);
            }
            if (r.InitialFolder is { Length: > 0 } folder && Directory.Exists(folder)
                && SHCreateItemFromParsingName(folder, IntPtr.Zero, typeof(IShellItem).GUID, out var item) == 0)
            {
                dialog.SetFolder(item);
                Marshal.ReleaseComObject(item);
            }

            var hr = dialog.Show(new IntPtr(r.OwnerWindow));
            if (hr == ERROR_CANCELLED_HR) return PickerResult.Cancelled(r.FilterIndex);
            if (hr < 0) Marshal.ThrowExceptionForHR(hr);

            dialog.GetFileTypeIndex(out var typeIndex);
            var paths = new List<string>();
            if (kind == PickerKind.Open && dialog is IFileOpenDialog open && open.GetResults(out var array) == 0)
            {
                array.GetCount(out var count);
                for (uint i = 0; i < count; i++)
                    if (array.GetItemAt(i, out var it) == 0) { paths.Add(PathOf(it)); Marshal.ReleaseComObject(it); }
                Marshal.ReleaseComObject(array);
            }
            else if (dialog.GetResult(out var single) == 0)
            {
                paths.Add(PathOf(single));
                Marshal.ReleaseComObject(single);
            }
            paths.RemoveAll(string.IsNullOrEmpty);
            if (paths.Count == 0) return PickerResult.Cancelled(r.FilterIndex);
            var result = new PickerResult
            {
                Status = PickerStatus.Selected,
                Paths = paths,
                FilterIndex = typeIndex > 0 ? (int)typeIndex - 1 : r.FilterIndex,
                Items = paths.Select(Describe).ToList(),
            };
            result.ReplaceConfirmed = kind == PickerKind.Save && File.Exists(paths[0]);
            return result;
        }
        finally
        {
            Marshal.ReleaseComObject(dialog);
        }
    }

    internal static PickedItem Describe(string path)
    {
        var item = new PickedItem { Path = path, Name = Path.GetFileName(path.TrimEnd('\\')) };
        try
        {
            if (Directory.Exists(path))
            {
                var d = new DirectoryInfo(path);
                item.IsDirectory = true;
                item.Exists = true;
                item.Modified = d.LastWriteTime;
            }
            else if (File.Exists(path))
            {
                var f = new FileInfo(path);
                item.Exists = true;
                item.Size = f.Length;
                item.Modified = f.LastWriteTime;
                item.IsOnlineOnly = ((int)f.Attributes & (0x400000 | 0x1000)) != 0;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return item;
    }

    private static string PathOf(IShellItem item)
    {
        if (item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var p) != 0 || p == IntPtr.Zero) return string.Empty;
        try { return Marshal.PtrToStringUni(p) ?? string.Empty; }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr pbc, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItem item);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetParent(out IShellItem ppsi);
        [PreserveSig] int GetDisplayName(uint sigdnName, out IntPtr ppszName);
        [PreserveSig] int GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int Compare(IShellItem psi, uint hint, out int piOrder);
    }

    [ComImport, Guid("b63ea76d-1f85-456f-a19c-48159efa858b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppvOut);
        [PreserveSig] int GetPropertyStore(int flags, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetPropertyDescriptionList(IntPtr keyType, ref Guid riid, out IntPtr ppv);
        [PreserveSig] int GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);
        [PreserveSig] int GetCount(out uint pdwNumItems);
        [PreserveSig] int GetItemAt(uint dwIndex, out IShellItem ppsi);
        [PreserveSig] int EnumItems(out IntPtr ppenumShellItems);
    }

    [ComImport, Guid("42f85136-db7e-439c-85f1-e4075d135fc8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr parent);
        void SetFileTypes(uint cFileTypes, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] rgFilterSpec);
        void SetFileTypeIndex(uint iFileType);
        void GetFileTypeIndex(out uint piFileType);
        void Advise(IntPtr pfde, out uint pdwCookie);
        void Unadvise(uint dwCookie);
        void SetOptions(uint fos);
        void GetOptions(out uint pfos);
        void SetDefaultFolder(IShellItem psi);
        void SetFolder(IShellItem psi);
        void GetFolder(out IShellItem ppsi);
        void GetCurrentSelection(out IShellItem ppsi);
        void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] int GetResult(out IShellItem ppsi);
        void AddPlace(IShellItem psi, int fdap);
        void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        void Close(int hr);
        void SetClientGuid(ref Guid guid);
        void ClearClientData();
        void SetFilter(IntPtr pFilter);
    }

    [ComImport, Guid("d57c7288-d4ad-4768-be02-9d969532d960"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOpenDialog : IFileDialog
    {
        // IFileDialog methods are redeclared by the runtime through inheritance of ComImport interfaces only when listed;
        // declare them again in vtable order.
        [PreserveSig] new int Show(IntPtr parent);
        new void SetFileTypes(uint cFileTypes, [MarshalAs(UnmanagedType.LPArray)] COMDLG_FILTERSPEC[] rgFilterSpec);
        new void SetFileTypeIndex(uint iFileType);
        new void GetFileTypeIndex(out uint piFileType);
        new void Advise(IntPtr pfde, out uint pdwCookie);
        new void Unadvise(uint dwCookie);
        new void SetOptions(uint fos);
        new void GetOptions(out uint pfos);
        new void SetDefaultFolder(IShellItem psi);
        new void SetFolder(IShellItem psi);
        new void GetFolder(out IShellItem ppsi);
        new void GetCurrentSelection(out IShellItem ppsi);
        new void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        new void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);
        new void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);
        new void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);
        new void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);
        [PreserveSig] new int GetResult(out IShellItem ppsi);
        new void AddPlace(IShellItem psi, int fdap);
        new void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
        new void Close(int hr);
        new void SetClientGuid(ref Guid guid);
        new void ClearClientData();
        new void SetFilter(IntPtr pFilter);
        [PreserveSig] int GetResults(out IShellItemArray ppenum);
        [PreserveSig] int GetSelectedItems(out IShellItemArray ppsai);
    }
}
