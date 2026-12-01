using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TiaAssist;

public static class WindowsIntegration
{
    private static readonly SemaphoreSlim DialogLock = new(1, 1);
    private static readonly IntPtr TopmostWindow = new(-1);
    private const uint EnabledPopup = 6;
    private const uint ShowWithoutMovingOrActivating = 0x0001 | 0x0002 | 0x0010 | 0x0040 | 0x0200;

    public static async Task<string?> Pick(bool folder, string initial, string language = "en")
    {
        if (!await DialogLock.WaitAsync(0)) throw new InvalidOperationException("A Windows dialog is already open.");
        try
        {
            var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                try
                {
                    var workingArea = Screen.FromHandle(GetForegroundWindow()).WorkingArea;
                    using var owner = new Form
                    {
                        ShowInTaskbar = false, TopMost = true, Opacity = 0,
                        FormBorderStyle = FormBorderStyle.None, Size = new System.Drawing.Size(1, 1),
                        StartPosition = FormStartPosition.Manual,
                        Location = new System.Drawing.Point(workingArea.Left + workingArea.Width / 2,
                            workingArea.Top + workingArea.Height / 2)
                    };
                    owner.Show();
                    using var foregroundTimer = new System.Windows.Forms.Timer { Interval = 50 };
                    var ownerHandle = owner.Handle;
                    foregroundTimer.Tick += (_, _) =>
                    {
                        // Raise the native dialog itself once its modal message loop is running.
                        IntPtr dialog = GetWindow(ownerHandle, EnabledPopup);
                        if (dialog == IntPtr.Zero || dialog == ownerHandle)
                            return;
                        if (!SetWindowPos(dialog, TopmostWindow, 0, 0, 0, 0, ShowWithoutMovingOrActivating))
                            return;
                        foregroundTimer.Stop();
                        SetForegroundWindow(dialog);
                    };
                    foregroundTimer.Start();
                    if (folder)
                    {
                        using var dialog = new FolderBrowserDialog
                        {
                            SelectedPath = initial,
                            Description = language == "de" ? "TIA Assist – Speicherordner" : "TIA Assist storage folder",
                            UseDescriptionForTitle = true
                        };
                        result.SetResult(dialog.ShowDialog(owner) == DialogResult.OK ? dialog.SelectedPath : null);
                        return;
                    }
                    using var file = new OpenFileDialog
                    {
                        CheckFileExists = true,
                        Title = language == "de" ? "TIA-Portal-Projekt auswählen" : "Select TIA Portal project",
                        Filter = language == "de" ? "TIA-Portal-Projekte|*.ap??;*.als??" : "TIA Portal projects|*.ap??;*.als??",
                        InitialDirectory = Path.GetDirectoryName(initial) ?? ""
                    };
                    result.SetResult(file.ShowDialog(owner) == DialogResult.OK ? file.FileName : null);
                }
                catch (Exception error) { result.SetException(error); }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return await result.Task;
        }
        finally { DialogLock.Release(); }
    }

    internal static byte[] Protect(byte[] bytes, bool decrypt)
    {
        var input = new Blob { Size = bytes.Length, Data = Marshal.AllocHGlobal(bytes.Length) };
        try
        {
            Marshal.Copy(bytes, 0, input.Data, bytes.Length);
            int success = decrypt
                ? Unprotect(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                : Protect(ref input, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (success == 0) throw new Win32Exception();
            try
            {
                var result = new byte[output.Size];
                Marshal.Copy(output.Data, result, 0, output.Size);
                return result;
            }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(input.Data); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Blob { public int Size; public IntPtr Data; }
    [DllImport("crypt32.dll", EntryPoint = "CryptProtectData", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int Protect(ref Blob input, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", EntryPoint = "CryptUnprotectData", SetLastError = true)]
    private static extern int Unprotect(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr window, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
