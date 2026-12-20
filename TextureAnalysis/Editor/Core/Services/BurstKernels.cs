using System;
using UnityEngine;

namespace Synthos.TextureAnalysis
{
    /// <summary>
    /// Runs the per-pixel loops as jobs (Burst-compiled when the Burst package is installed),
    /// falling back to the plain loops when a job can't run.
    /// </summary>
    internal static class BurstKernels
    {
        /// <summary>False runs the plain loops (tests compare the two).</summary>
        internal static bool Enabled = true;

        private static bool s_warned;

        /// <summary>
        /// Runs <paramref name="job"/>; false when jobs are off or it couldn't be scheduled,
        /// in which case the caller runs its plain loop.
        /// </summary>
        internal static bool Run(Action job)
        {
            if (!Enabled)
                return false;
            try
            {
                job();
                return true;
            }
            catch (Exception e)
            {
                if (!s_warned)
                {
                    s_warned = true;
                    Debug.LogWarning($"[TextureAnalysis] Fast pixel loop unavailable, using the plain one: {e.Message}");
                }
                return false;
            }
        }
    }
}
