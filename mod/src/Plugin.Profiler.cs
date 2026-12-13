using System;
using System.IO;
using System.Text;
using System.Threading;
using BepInEx;
using UnityEngine;

namespace FieldPadRuTweaks
{
    // DIAGNOSTIC ONLY (feature/start-fps-diag). Instruments the hot prefixes
    // so the user can measure where the Start-menu frame tax lives:
    // WrapPrefix vs its stack walk vs its _t() call, SmallTextPrefix vs
    // DrawRu, TCached hit/miss, SmallWidth/TextWidth/Text/T/Tip paths.
    // Enabled only via [Profiler] Enabled in the BepInEx config; with it
    // off every hook below is a single bool check and the mod behaves
    // exactly as release 1.2.1. Never ship to Workshop from this branch.
    public partial class Plugin : BaseUnityPlugin
    {
        private static bool _profiling;
        private static float _profNextDump;

        // Indices into ProfCalls/ProfTicks. Nested pairs (Small>DrawRu,
        // Wrap>WrapStack/WrapT) are intentional: the child time is inside
        // the parent, so subtract to get the remainder.
        private const int ProfText = 0, ProfTextW = 1, ProfSmall = 2, ProfDrawRu = 3,
            ProfT = 4, ProfRules = 5, ProfWrap = 6, ProfTip = 7, ProfStack = 8,
            ProfWrapStack = 9, ProfWrapT = 10, ProfSmallW = 11, ProfCount = 12;
        private static readonly long[] ProfCalls = new long[ProfCount];
        private static readonly long[] ProfTicks = new long[ProfCount];
        private static long _profFrames;
        private static long _profTextCyr;
        private static long _profTextFit;
        private static long _profCacheHit;
        private static long _profCacheMiss;
        private static long _profOffGetCalls;
        private static long _profOffGetTicks;

        private static readonly string[] ProfNames =
            { "Text", "TextW", "SmallText", "DrawRu", "T", "ApplyRules",
              "Wrap", "Tip", "StackWalks", "WrapStack", "WrapT", "SmallW" };

        private static long ProfNow()
        {
            return _profiling ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
        }

        private static void ProfEnd(int idx, long t0)
        {
            if (!_profiling)
                return;
            Interlocked.Increment(ref ProfCalls[idx]);
            Interlocked.Add(ref ProfTicks[idx],
                System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }

        private static void ProfTick(int idx, long t0)
        {
            if (!_profiling)
                return;
            Interlocked.Increment(ref ProfCalls[idx]);
            Interlocked.Add(ref ProfTicks[idx],
                System.Diagnostics.Stopwatch.GetTimestamp() - t0);
        }

        private void ProfUpdate()
        {
            if (!_profiling)
                return;
            Interlocked.Increment(ref _profFrames);
            float now = Time.realtimeSinceStartup;
            if (now >= _profNextDump)
            {
                _profNextDump = now + 1f;
                ProfDump();
            }
        }

        private void ProfDump()
        {
            try
            {
                var sb = new StringBuilder();
                long frames = Interlocked.Exchange(ref _profFrames, 0);
                sb.Append("PROF frames=").Append(frames);
                double freq = System.Diagnostics.Stopwatch.Frequency;
                for (int i = 0; i < ProfCount; i++)
                {
                    long calls = Interlocked.Exchange(ref ProfCalls[i], 0);
                    long ticks = Interlocked.Exchange(ref ProfTicks[i], 0);
                    double ms = freq > 0 ? ticks * 1000.0 / freq : 0;
                    sb.Append(' ').Append(ProfNames[i]).Append('=').Append(calls)
                        .Append('/').Append(ms.ToString("F2")).Append("ms");
                }
                long cyr = Interlocked.Exchange(ref _profTextCyr, 0);
                long fit = Interlocked.Exchange(ref _profTextFit, 0);
                long hit = Interlocked.Exchange(ref _profCacheHit, 0);
                long miss = Interlocked.Exchange(ref _profCacheMiss, 0);
                long oc = Interlocked.Exchange(ref _profOffGetCalls, 0);
                long ot = Interlocked.Exchange(ref _profOffGetTicks, 0);
                double oms = freq > 0 ? ot * 1000.0 / freq : 0;
                sb.Append(" textCyr=").Append(cyr).Append(" fit=").Append(fit)
                    .Append(" tcacheHit=").Append(hit).Append(" miss=").Append(miss)
                    .Append(" offGet=").Append(oc).Append('/').Append(oms.ToString("F2")).Append("ms");
                string line = sb.ToString();
                Logger.LogWarning(line);
                string dir = Path.GetDirectoryName(Info.Location) ?? ".";
                File.AppendAllText(Path.Combine(dir, "profiler.log"), line + "\n");
            }
            catch
            {
            }
        }
    }
}
