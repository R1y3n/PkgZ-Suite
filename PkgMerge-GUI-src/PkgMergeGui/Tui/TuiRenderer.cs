#nullable enable
using System.Runtime.InteropServices;
using System.Text;

namespace PkgMergeGui.Tui;

internal enum TuiColor { Default, Header, Accent, Good, Warn, Bad, Muted }

/// <summary>One logical row of the TUI. Rows are always fitted to the current terminal width, so resizing can never wrap.</summary>
internal sealed class TuiLine
{
    readonly List<(string Text, TuiColor Color)> parts = new();

    public TuiLine Add(string text, TuiColor color = TuiColor.Default)
    {
        if (!string.IsNullOrEmpty(text)) parts.Add((text, color));
        return this;
    }

    /// <summary>Renders exactly <paramref name="width"/> visible columns (padded/truncated), including ANSI color if enabled.</summary>
    public string Render(int width, bool ansi)
    {
        var sb = new StringBuilder(Math.Max(width, 16) + 32);
        int used = 0;
        foreach (var part in parts)
        {
            if (used >= width) break;
            bool colored = ansi && part.Color != TuiColor.Default;
            if (colored) sb.Append(Palette(part.Color));
            foreach (char raw in part.Text)
            {
                if (used >= width) break;
                char c = raw == '\r' || raw == '\n' || raw == '\t' ? ' ' : raw;
                sb.Append(c);
                used++;
            }
            if (colored) sb.Append(TuiRenderer.Reset);
        }
        while (used < width) { sb.Append(' '); used++; }
        if (ansi) sb.Append(TuiRenderer.Reset);
        return sb.ToString();
    }

    static string Palette(TuiColor color) => color switch
    {
        TuiColor.Header => "\u001b[1;35m",
        TuiColor.Accent => "\u001b[1;36m",
        TuiColor.Good => "\u001b[1;32m",
        TuiColor.Warn => "\u001b[1;33m",
        TuiColor.Bad => "\u001b[1;31m",
        TuiColor.Muted => "\u001b[90m",
        _ => "",
    };
}

/// <summary>
/// Redraws the whole frame from the top on every change. No cursor positioning, no per-cell updates, no assumptions about
/// where the terminal cursor was: a resize is just a frame with a different width/height. On terminals without ANSI we
/// fall back to plain newline-separated frames (throttled) and echoed typing, which cannot be corrupted by a resize.
/// </summary>
internal sealed class TuiRenderer : IDisposable
{
    public const string Reset = "\u001b[0m";
    const string Clear = "\u001b[2J";
    const string Home = "\u001b[H";
    const string HideCursor = "\u001b[?25l";
    const string ShowCursor = "\u001b[?25h";

    readonly TextWriter output;
    string lastFrame = "";
    DateTime lastDraw = DateTime.MinValue;

    public bool Ansi { get; }
    public int Width { get; private set; } = 79;
    public int Height { get; private set; } = 23;

    public TuiRenderer()
    {
        // Capture the writer once. Tooling.Run temporarily swaps Console.Out while the merge engine emits progress JSON;
        // writing through a captured reference keeps TUI frames out of the engine's log pipe.
        output = Console.Out;
        Ansi = TuiConsole.DetectAnsi();
        RefreshSize();
        if (Ansi) output.Write(HideCursor);
    }

    public void RefreshSize()
    {
        try
        {
            Width = Math.Max(1, Console.WindowWidth - 1);   // leave the last column free: terminals wrap when it is touched
            Height = Math.Max(1, Console.WindowHeight - 1);
        }
        catch
        {
            Width = 79; Height = 23;
        }
    }

    public void Draw(IReadOnlyList<TuiLine> lines, bool force = false)
    {
        RefreshSize();
        var sb = new StringBuilder();
        if (Ansi) sb.Append(Clear).Append(Home);
        int count = Math.Min(lines.Count, Height);
        for (int i = 0; i < count; i++)
        {
            sb.Append(lines[i].Render(Width, Ansi)).Append('\n');
        }
        string frame = sb.ToString();
        if (frame == lastFrame && !force) return;
        // Plain terminals have no cursor movement: repainting too often would just scroll the screen away. Throttle
        // those repaints; prompt echo in fallback mode is handled separately with Echo().
        if (!Ansi && !force && (DateTime.UtcNow - lastDraw).TotalMilliseconds < 700) return;
        output.Write(frame);
        output.Flush();
        lastFrame = frame;
        lastDraw = DateTime.UtcNow;
    }

    /// <summary>Echo a typed character/prompt in plain (non-ANSI) mode, where the whole frame is not redrawn while typing.</summary>
    public void Echo(string text)
    {
        output.Write(text);
        output.Flush();
    }

    public void Dispose()
    {
        if (Ansi)
        {
            output.Write(Reset + ShowCursor + Clear + Home);
            output.Flush();
        }
    }
}

internal static class TuiConsole
{
    const int STD_OUTPUT_HANDLE = -11;
    const uint ENABLE_PROCESSED_OUTPUT = 0x0001;
    const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    public static bool HasConsole
    {
        get
        {
            try { return !Console.IsInputRedirected && !Console.IsOutputRedirected; }
            catch { return false; }
        }
    }

    public static bool DetectAnsi()
    {
        try
        {
            if (!HasConsole) return false;
            if (Environment.GetEnvironmentVariable("NO_COLOR") != null) return false;
            if (string.Equals(Environment.GetEnvironmentVariable("TERM"), "dumb", StringComparison.OrdinalIgnoreCase)) return false;
            return OperatingSystem.IsWindows() ? EnableWindowsVt() : true;
        }
        catch { return false; }
    }

    /// <summary>Gives an explicit --tui run a console even though the published Windows binary is a WinExe.</summary>
    public static void AllocConsole()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { if (!AllocConsoleNative()) { /* already attached to a console; nothing to do */ } } catch { }
    }

    /// <summary>Hides the console window when the browser mode is explicitly requested on Windows.</summary>
    public static void HideWindow()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { ShowWindow(GetConsoleWindow(), 0); } catch { }
    }

    static bool EnableWindowsVt()
    {
        IntPtr h = GetStdHandle(STD_OUTPUT_HANDLE);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        if (!GetConsoleMode(h, out uint mode)) return false;
        return SetConsoleMode(h, mode | ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
    }

    [DllImport("kernel32.dll")] static extern IntPtr GetStdHandle(int handle);
    [DllImport("kernel32.dll")] static extern bool GetConsoleMode(IntPtr handle, out uint mode);
    [DllImport("kernel32.dll")] static extern bool SetConsoleMode(IntPtr handle, uint mode);
    [DllImport("kernel32.dll")] static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("kernel32.dll", EntryPoint = "AllocConsole")] static extern bool AllocConsoleNative();
}
