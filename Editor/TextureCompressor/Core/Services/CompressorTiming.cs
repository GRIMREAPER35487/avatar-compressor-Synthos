using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace dev.limitex.avatar.compressor.editor.texture
{
    /// <summary>
    /// Where a build's compression time goes, step by step. Read-only: it only measures, and
    /// the build hook logs one line per build.
    /// </summary>
    internal static class CompressorTiming
    {
        private static readonly Dictionary<string, (double Ms, int Calls)> s_steps =
            new Dictionary<string, (double, int)>();
        private static readonly Dictionary<string, int> s_counts = new Dictionary<string, int>();
        private static long s_start;

        internal static void Begin()
        {
            s_steps.Clear();
            s_counts.Clear();
            s_start = Stopwatch.GetTimestamp();
        }

        internal static Scope Measure(string step) => new Scope(step);

        internal static void Count(string what)
        {
            s_counts.TryGetValue(what, out int n);
            s_counts[what] = n + 1;
        }

        internal static int CountOf(string what) => s_counts.TryGetValue(what, out int n) ? n : 0;

        internal static double Seconds(string step) =>
            s_steps.TryGetValue(step, out var s) ? s.Ms / 1000.0 : 0;

        private static void Add(string step, double ms)
        {
            s_steps.TryGetValue(step, out var s);
            s_steps[step] = (s.Ms + ms, s.Calls + 1);
        }

        /// <summary>One line: the total and each step, largest first.</summary>
        internal static string Summary()
        {
            double total = (Stopwatch.GetTimestamp() - s_start) * 1000.0 / Stopwatch.Frequency;
            double measured = s_steps.Values.Sum(s => s.Ms);
            var parts = s_steps
                .OrderByDescending(s => s.Value.Ms)
                .Where(s => s.Value.Ms >= 50)
                .Select(s => $"{s.Key} {s.Value.Ms / 1000:0.0}s" + (s.Value.Calls > 1 ? $" ({s.Value.Calls}x)" : ""))
                .ToList();
            if (total - measured >= 100)
                parts.Add($"other {(total - measured) / 1000:0.0}s");
            string counts = s_counts.Count == 0
                ? ""
                : " | " + string.Join(", ", s_counts.OrderBy(c => c.Key).Select(c => $"{c.Key}: {c.Value}"));
            return $"{total / 1000:0.0}s: " + string.Join(" · ", parts) + counts;
        }

        internal readonly struct Scope : IDisposable
        {
            private readonly string _step;
            private readonly long _start;

            internal Scope(string step)
            {
                _step = step;
                _start = Stopwatch.GetTimestamp();
            }

            public void Dispose()
            {
                if (_step != null)
                    Add(_step, (Stopwatch.GetTimestamp() - _start) * 1000.0 / Stopwatch.Frequency);
            }
        }
    }
}
