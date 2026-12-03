using System;
using System.IO;
using UnityEngine;

// ####################################################################
// Load a mod asset bundle through AssetBundleManager, but check its
// preload table first. Bundles with out of range container entries
// are repaired in memory and loaded with LoadFromMemory, then
// registered under the same key vanilla uses, so every later call
// (AssetBundleManager.Get etc.) works unchanged. Valid bundles, and
// anything we can't check, take the unchanged vanilla path.
// ####################################################################

public static class SafeBundleLoader
{

    public static void LoadAssetBundle(string bundle)
    {
        var abm = AssetBundleManager.Instance;
        // Same key and early out as AssetBundleManager.LoadAssetBundle
        if (abm.dictAssetBundleRefs.ContainsKey(bundle + 1)) return;
        try
        {
            if (TryLoadRepaired(abm, bundle)) return;
        }
        catch (Exception ex)
        {
            Log.Warning("[OCB] Could not check preload table of {0}: {1}",
                bundle, ex.Message);
        }
        abm.LoadAssetBundle(bundle);
    }

    static bool TryLoadRepaired(AssetBundleManager abm, string bundle)
    {
        // Mod bundles always come with a rooted path
        if (string.IsNullOrEmpty(bundle)) return false;
        if (!Path.IsPathRooted(bundle)) return false;
        if (!File.Exists(bundle)) return false;
        var res = BundlePreloadRepair.Check(bundle);
        if (res.Skipped != null)
        {
            Log.Out("[OCB] Preload check skipped for {0}: {1}",
                Path.GetFileName(bundle), res.Skipped);
            return false;
        }
        if (res.Repaired == null) return false;
        Log.Warning("[OCB] Asset bundle {0} has {1} container entries that point" +
            " past its preload table (a bundle tool pruned the table without" +
            " renumbering). Loading a repaired copy from memory. Rebuild the" +
            " bundle to fix it for good.", bundle, res.BadEntries);
        var ab = AssetBundle.LoadFromMemory(res.Repaired);
        if (ab == null)
        {
            KLog.Error("[OCB] Loading repaired bundle {0} failed, using the original", bundle);
            return false;
        }
        abm.dictAssetBundleRefs.Add(bundle + 1,
            new AssetBundleManager.AssetBundleRef(bundle, 1) { assetBundle = ab });
        return true;
    }

}
