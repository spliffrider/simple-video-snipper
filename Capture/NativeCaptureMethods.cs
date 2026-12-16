using System.Runtime.InteropServices;

namespace SimpleVideoSnipper;

internal static class NativeCaptureMethods
{
    private const uint ExcludeFromCapture = 0x11;

    [DllImport("user32.dll")]
    public static extern nint MonitorFromPoint(Point point, uint flags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, nint processId);

    [DllImport("user32.dll")]
    private static extern nint GetKeyboardLayout(uint threadId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char character, nint layout);

    public static Keys? UnmodifiedKey(char character)
    {
        var thread = GetWindowThreadProcessId(GetForegroundWindow(), 0);
        var key = VkKeyScanEx(character, GetKeyboardLayout(thread));
        // The high byte contains required modifiers. Never turn e.g. AltGr+2 into a bare 2.
        return key is > 0 and < 0xff ? (Keys)key : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);

    public static bool ExcludeWindow(Form form) => SetWindowDisplayAffinity(form.Handle, ExcludeFromCapture);
}
