using System.Runtime.InteropServices;
using System.Text;
using TiaAssist;

internal static class DesktopDialogTest
{
    public static async Task Run()
    {
        IntPtr previous = GetForegroundWindow();
        Task<string?> pick = WindowsIntegration.Pick(false, "");
        IntPtr dialog = IntPtr.Zero;
        try
        {
            for (int attempt = 0; attempt < 100; attempt++)
            {
                EnumWindows((window, _) =>
                {
                    GetWindowThreadProcessId(window, out int process);
                    if (process != Environment.ProcessId || !IsWindowVisible(window))
                        return true;
                    var title = new StringBuilder(160);
                    GetWindowText(window, title, title.Capacity);
                    if (title.ToString() != "Select TIA Portal project")
                        return true;
                    dialog = window;
                    return false;
                }, IntPtr.Zero);
                if (dialog != IntPtr.Zero) break;
                await Task.Delay(50);
            }
            if (dialog == IntPtr.Zero)
                throw new InvalidOperationException("The native dialog did not appear on the test desktop.");
            await Task.Delay(250);
            if ((GetWindowLong(dialog, -20) & 8) == 0)
                throw new InvalidOperationException("The native dialog was not topmost.");
            if (previous != IntPtr.Zero && IsWindowVisible(previous) && !IsAbove(dialog, previous))
                throw new InvalidOperationException("The dialog was behind the previous foreground window.");
        }
        finally
        {
            if (dialog != IntPtr.Zero)
                PostMessage(dialog, 0x0010, IntPtr.Zero, IntPtr.Zero);
        }
        if (await pick.WaitAsync(TimeSpan.FromSeconds(5)) != null)
            throw new InvalidOperationException("The canceled file picker returned a selection.");
        Console.WriteLine("Passed: the native project dialog appeared above the previous window and canceled normally.");
    }

    private static bool IsAbove(IntPtr first, IntPtr second)
    {
        for (IntPtr window = GetWindow(first, 2); window != IntPtr.Zero; window = GetWindow(window, 2))
            if (window == second) return true;
        return false;
    }

    private delegate bool WindowVisitor(IntPtr window, IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr state);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out int process);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder text, int length);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
}
