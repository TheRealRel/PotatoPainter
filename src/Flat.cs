// Walls under paint drawn flat while VPO is on.
// VPO 2.2.0 swaps the game's piece shaders for its own (VPO/Piece, ...). Its vertex stage moves every vertex by a fixed
// sine "ripple" whenever the material's _RippleDistance isn't 0 (VPOUnity/Assets/Shaders/Piece.shader, read 2026-11-18):
// 3 cm on wood walls, 5 cm on stone blocks (the game's materials). Paint lies 4 mm above the real mesh, so the rippled wall
// covers it in spots (tests 2026-11-16 to 11-18; whole with VPO off). The game's own shader doesn't push placed walls out
// like that, so a painted wall gets a copy of its material with the ripple at 0, which is how it looks without VPO.
// The wobble can't be followed instead: VPO's per-vertex phase is a GPU sin hash the CPU can't reproduce.
// VPO usually draws a piece itself (its indirect renderer), with the materials it saved when it registered the prefab, so
// a material swap on the piece's renderer never shows (fix-d test 2026-11-18: renderer enabled False). The piece is handed
// back to Unity's drawing first, by switching off its VPOBatchedPrefab: VPO's own switch (OnDisable -> fallback to Unity
// rendering; VPO does the same for fish out of view). Only painted pieces lose VPO's batching, and only while painted.
// Only renderers already drawn with a VPO shader are touched; one copy per source material. Not done through MaterialMan:
// its property block goes to every renderer under the object, which would take our paint's own colour block away.
// Performance: work happens only when paint is built or removed, never per frame (Tick returns at once when nothing waits).
using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace PotatoPainter
{
    internal static class Flat
    {
        private static readonly int Ripple = Shader.PropertyToID("_RippleDistance");
        private static readonly Dictionary<Material, Material> flatOf = new Dictionary<Material, Material>();
        private static readonly Dictionary<Renderer, (Material[] original, int paints, Behaviour vpo)> held = new Dictionary<Renderer, (Material[], int, Behaviour)>();
        private static readonly Dictionary<Behaviour, int> vpoOff = new Dictionary<Behaviour, int>();   // VPO switched off, per piece, for how many renderers
        // Let go of, but given back only after a second: the preview is cleared and traced again up to ten times a second, which
        // would otherwise switch VPO off and on for the wall under the aim each time.
        private static readonly Dictionary<Renderer, float> letGo = new Dictionary<Renderer, float>();
        private static readonly List<Renderer> due = new List<Renderer>();
        private const float GiveBackAfter = 1f;
        private static Type vpoType;
        private static bool vpoLooked;

        private static bool Rippled(Material m) =>
            m && m.shader && m.shader.name.StartsWith("VPO/", StringComparison.Ordinal) && m.HasProperty(Ripple) && m.GetFloat(Ripple) != 0f;

        // VPO's per-piece drawing switch on the piece this renderer belongs to; null without VPO.
        private static Behaviour VpoOf(Renderer r)
        {
            if (!vpoLooked) { vpoLooked = true; vpoType = AccessTools.TypeByName("ValheimPerformanceOptimizations.Patches.IndirectRendering.VPOBatchedPrefab"); }
            return vpoType == null ? null : r.GetComponentInParent(vpoType, true) as Behaviour;
        }

        // A paint (or the preview) lies on this renderer. True when the renderer is (now) drawn flat for it.
        internal static bool Hold(Renderer r)
        {
            if (!r) return false;
            if (held.TryGetValue(r, out var h)) { held[r] = (h.original, h.paints + 1, h.vpo); letGo.Remove(r); return true; }
            var mats = r.sharedMaterials;
            bool any = false;
            var flat = new Material[mats.Length];
            for (int i = 0; i < mats.Length; i++)
            {
                var m = mats[i];
                if (!Rippled(m)) { flat[i] = m; continue; }
                if (!flatOf.TryGetValue(m, out var f) || !f)
                {
                    f = new Material(m) { name = m.name + " (PotatoPainter flat)" };
                    f.SetFloat(Ripple, 0f);
                    flatOf[m] = f;
                }
                flat[i] = f; any = true;
            }
            if (!any) return false;
            // Unity's drawing first, so the flat material is the one on screen.
            var vpo = VpoOf(r);
            if (vpo)
            {
                vpoOff.TryGetValue(vpo, out int n);
                vpoOff[vpo] = n + 1;
                if (n == 0) vpo.enabled = false;
            }
            r.sharedMaterials = flat;
            held[r] = (mats, 1, vpo);
            return true;
        }

        internal static void Release(Renderer r)
        {
            if (ReferenceEquals(r, null) || !held.TryGetValue(r, out var h)) return;
            if (h.paints > 1) { held[r] = (h.original, h.paints - 1, h.vpo); return; }
            held[r] = (h.original, 0, h.vpo);
            letGo[r] = Time.time;
        }

        // From the plugin's LateUpdate: renderers let go of a second ago get their materials and VPO's drawing back.
        internal static void Tick()
        {
            if (letGo.Count == 0) return;
            float now = Time.time;
            due.Clear();
            foreach (var kv in letGo) if (now - kv.Value >= GiveBackAfter) due.Add(kv.Key);
            foreach (var r in due)
            {
                letGo.Remove(r);
                if (!held.TryGetValue(r, out var h) || h.paints > 0) continue;
                held.Remove(r);
                if (r) r.sharedMaterials = h.original;
                if (h.vpo && vpoOff.TryGetValue(h.vpo, out int n))
                {
                    if (n > 1) vpoOff[h.vpo] = n - 1;
                    else { vpoOff.Remove(h.vpo); h.vpo.enabled = true; }
                }
                else if (!ReferenceEquals(h.vpo, null)) vpoOff.Remove(h.vpo);   // piece destroyed: forget it
            }
        }
    }
}
