using System.Text;

namespace PkgMergeGui.Services;

/// <summary>Runs the merge engine embedded in this executable; no companion PkgMerge file is required.</summary>
public static class Tooling
{
    static readonly object gate = new();

    public static int Run(string args, Action<string> stdout, Action<string> stderr)
    {
        var argv = SplitArgs(args);
        lock (gate)
        {
            var oldOut = Console.Out;
            var oldErr = Console.Error;
            try
            {
                Console.SetOut(new LineWriter(stdout));
                Console.SetError(new LineWriter(stderr));
                return PkgMergeEngine.Run(argv);
            }
            finally
            {
                Console.SetOut(oldOut);
                Console.SetError(oldErr);
            }
        }
    }

    static string[] SplitArgs(string input)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        bool quoted = false;
        foreach (var c in input)
        {
            if (c == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(c) && !quoted)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
            }
            else current.Append(c);
        }
        if (current.Length > 0) result.Add(current.ToString());
        return result.ToArray();
    }

    sealed class LineWriter : TextWriter
    {
        readonly Action<string> write;
        public LineWriter(Action<string> write) => this.write = write;
        public override Encoding Encoding => Encoding.UTF8;
        public override void WriteLine(string? value) => write(value ?? "");
        public override void Write(char value) => write(value.ToString());
        public override void Write(string? value) { if (!string.IsNullOrEmpty(value)) write(value); }
    }
}
