using System;

namespace SparkCoop.Core
{
    /// <summary>
    /// Guards for Harmony patches: a failure inside the mod must never break the game's own code
    /// path, so every hook falls back to the game's normal behaviour and logs (rate limited).
    /// </summary>
    internal static class Safe
    {
        public static void Run(string name, Action hook)
        {
            try { hook(); }
            catch (Exception e)
            {
                Log.WarnRateLimited("hook-" + name, "Patches", $"{name} failed: {e.GetType().Name}: {e.Message}\n{e.StackTrace}", 10f);
            }
        }
    }
}
