using System.Threading;

namespace LibOrbisPkg.Util
{
    /// <summary>
    /// Process-wide progress counters, updated by the builder as it works. Purely additive instrumentation:
    /// nothing reads these unless a caller (e.g. PkgMerge's --progress mode) chooses to poll them, so default
    /// behavior and output are unchanged. Safe to update from multiple threads (Interlocked only).
    /// </summary>
    public static class ProgressState
    {
        public static long PfscWritten, PfscTotal;         // bytes of the compressed inner image written so far / total
        public static long SignBlocksDone, SignBlocksTotal; // data blocks signed+encrypted so far / total

        public static void Reset()
        {
            Interlocked.Exchange(ref PfscWritten, 0);
            Interlocked.Exchange(ref PfscTotal, 0);
            Interlocked.Exchange(ref SignBlocksDone, 0);
            Interlocked.Exchange(ref SignBlocksTotal, 0);
        }
    }
}
