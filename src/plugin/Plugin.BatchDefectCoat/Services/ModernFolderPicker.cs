using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Plugin.BatchDefectCoat.Services
{
    /// <summary>
    /// 基于 Windows Vista+ 通用文件对话框的文件夹选择器。
    /// 支持地址栏输入/粘贴路径，替代只能逐级点选的旧版 FolderBrowserDialog。
    /// </summary>
    public static class ModernFolderPicker
    {
        private const uint FOS_PICKFOLDERS = 0x00000020;
        private const uint FOS_FORCEFILESYSTEM = 0x00000040;
        private const uint FOS_PATHMUSTEXIST = 0x00000800;
        private const uint SIGDN_FILESYSPATH = 0x80058000;

        /// <summary>弹出文件夹选择对话框，取消或失败返回 null。</summary>
        public static string PickFolder(string title, string initialDirectory = null)
        {
            try
            {
                IFileDialog dialog = (IFileDialog)new FileOpenDialog();
                try
                {
                    uint options;
                    dialog.GetOptions(out options);
                    dialog.SetOptions(options | FOS_PICKFOLDERS | FOS_FORCEFILESYSTEM | FOS_PATHMUSTEXIST);
                    if (!string.IsNullOrWhiteSpace(title))
                        dialog.SetTitle(title);
                    if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                    {
                        IShellItem initialItem = null;
                        try
                        {
                            Guid iid = typeof(IShellItem).GUID;
                            if (SHCreateItemFromParsingName(initialDirectory, IntPtr.Zero, ref iid, out initialItem) == 0 && initialItem != null)
                                dialog.SetFolder(initialItem);
                        }
                        catch { }
                        finally
                        {
                            if (initialItem != null) Marshal.ReleaseComObject(initialItem);
                        }
                    }

                    int hr = dialog.Show(IntPtr.Zero);
                    if (hr != 0) return null;

                    IShellItem item;
                    dialog.GetResult(out item);
                    if (item == null) return null;
                    try
                    {
                        string path;
                        item.GetDisplayName(SIGDN_FILESYSPATH, out path);
                        return string.IsNullOrWhiteSpace(path) ? null : path;
                    }
                    finally
                    {
                        Marshal.ReleaseComObject(item);
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(dialog);
                }
            }
            catch
            {
                // 极老系统或 COM 不可用时退回旧对话框，保证功能不中断。
                using (System.Windows.Forms.FolderBrowserDialog fallback = new System.Windows.Forms.FolderBrowserDialog())
                {
                    fallback.Description = title ?? string.Empty;
                    if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
                        fallback.SelectedPath = initialDirectory;
                    return fallback.ShowDialog() == System.Windows.Forms.DialogResult.OK ? fallback.SelectedPath : null;
                }
            }
        }

        [ComImport]
        [Guid("DC1C5A9C-E88A-4dde-A5A1-60F82A20AEF7")]
        private class FileOpenDialog
        {
        }

        [ComImport]
        [Guid("42f85136-db7e-439c-85f1-e4075d135fc8")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IFileDialog
        {
            [PreserveSig]
            int Show(IntPtr parent);
            void SetFileTypes(uint cFileTypes, IntPtr rgFilterSpec);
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
            void GetResult(out IShellItem ppsi);
            void AddPlace(IShellItem psi, int fdap);
            void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExtension);
            void Close(int hr);
            void SetClientGuid(ref Guid guid);
            void ClearClientData();
            void SetFilter(IntPtr pFilter);
        }

        [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
        private static extern int SHCreateItemFromParsingName(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPath,
            IntPtr pbc,
            ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out IShellItem ppv);

        [ComImport]
        [Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IShellItem
        {
            void BindToHandler(IntPtr pbc, ref Guid bhid, ref Guid riid, out IntPtr ppv);
            void GetParent(out IShellItem ppsi);
            void GetDisplayName(uint sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName);
            void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);
            void Compare(IShellItem psi, uint hint, out int piOrder);
        }
    }
}
