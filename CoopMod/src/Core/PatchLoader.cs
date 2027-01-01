using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;

namespace SparkCoop.Core
{
    /// <summary>
    /// Marks a patch that co-op cannot do without. If it does not attach, hosting and joining are
    /// refused: a half-synced run costs players their save, a refusal costs them nothing.
    /// Patches without this mark only lose their own small feature.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class RequiredPatchAttribute : Attribute
    {
        public string Feature { get; }
        public RequiredPatchAttribute(string feature) => Feature = feature;
    }

    /// <summary>
    /// Applies every Harmony patch class in this assembly one class at a time.
    /// One broken target (renamed method after a game update) then only disables that one
    /// feature and is named in the log, instead of PatchAll() aborting the whole mod.
    /// </summary>
    internal static class PatchLoader
    {
        private static readonly List<string> _missing = new List<string>();
        private static bool _done;

        /// <summary>Why co-op can't run on this game version, or null if every required patch attached.</summary>
        public static string Problem =>
            !_done ? "The mod did not finish loading. See MelonLoader/Latest.log."
            : _missing.Count == 0 ? null
            : $"This version of the mod does not work with the installed game ({string.Join(", ", _missing.ToArray())}). Update the mod.";

        public static void ApplyAll(HarmonyLib.Harmony harmony)
        {
            var failures = new List<string>();
            int applied = 0;
            var patchTypes = typeof(PatchLoader).Assembly.GetTypes()
                .Where(t => t.GetCustomAttributes(typeof(HarmonyPatch), false).Length > 0)
                .OrderBy(t => t.FullName);

            foreach (var type in patchTypes)
            {
                string failure = null;
                try
                {
                    var patched = harmony.CreateClassProcessor(type).Patch();
                    if (patched == null || patched.Count == 0) failure = "found nothing to patch";
                }
                catch (Exception e)
                {
                    failure = (e.InnerException ?? e).Message;
                }
                if (failure == null) { applied++; continue; }
                var required = (RequiredPatchAttribute)Attribute.GetCustomAttribute(type, typeof(RequiredPatchAttribute));
                if (required != null && !_missing.Contains(required.Feature)) _missing.Add(required.Feature);
                failures.Add($"{type.Name}{(required != null ? " (required)" : "")}: {failure}");
            }
            _done = true;

            Log.Info("Patches", $"{applied} patch groups applied, {failures.Count} failed.");
            foreach (var f in failures) Log.Error("Patches", "FAILED " + f);
            if (_missing.Count > 0) Log.Error("Patches", "Co-op is disabled: " + Problem);
        }
    }
}
