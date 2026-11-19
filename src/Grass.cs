// Grass, flowers and other ground clutter are left out under paint on the ground, so a rune on a meadow can be seen (test
// 0.1.1: the ground paints were there, hidden in the grass). Each clump is left out when any of it could reach over the
// rune, not only when it is rooted under it: a meadow grass clump is the mesh "default" (0.91 m across) drawn at the
// InstanceRenderer's m_scale (1.5, 2, 1.5) times the clutter's random scale (InstanceRenderer.AddInstance), so its blades
// reach about 0.7 m or more from its root (0.1.2 only left out clumps rooted under the rune: no visible change). Nothing is changed in the world: the game's own "clear
// vegetation" ground paint was not used, because it also turns dirt, paths and paving under it back to plain ground
// (Heightmap.PaintCleared lerps the whole paint mask colour to (0, 0, 0, 0) for ClearVegetation) and stays when the rune
// is removed. Here the clutter comes back as soon as the paint is gone.
// How the game places clutter (assembly_valheim, read 2026-10-30): ClutterSystem.GenerateVegPatch picks points in a patch,
// asks GetGroundInfo(point, out ground point, out normal, out heightmap, out biome) and skips the point when that returns
// false. Right after that test this mod adds its own: skip the point when that clutter, rooted there, could reach over a
// ground paint. ResetGrass(centre, radius) marks the patches there to be made again.
// Each rune's own choice, saved with it (1.0.2; the user, 2026-11-18: "can cutting grass be a toggle for the side menu?",
// then "Per rune" after test 1.0.3-grass-b; runes from before keep it cut: "Keep cut"). The transpiler is only in while
// a loaded rune with the cut lies on the ground, and comes out Hold seconds after the last one went.
// FarLands 1.4.1 and SteadyFrame (one shared GPU grass code) build grass on a background thread only while no other mod
// patches GenerateVegPatch (GpuGrass.ForeignBuild, decompiled 2026-11-18), so with the cut on they build all grass the
// game's slower way. Off, the transpiler isn't in at all. They look once per world and keep the answer in a static field
// (GpuGrass._foreignChecked); Switch clears it so they look again at once (test 1.0.3-grass-a: with only the once-per-world
// look the button did nothing until a reload). If that field is gone in a later version, a change shows from the next
// world load on, and the panel says so.
using System.Collections.Generic;
using BepInEx.Bootstrap;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using UnityEngine;

namespace PotatoPainter
{
    internal static class Grass
    {
        // Added to each clutter's reach (wind sway), and how far above or below the paint's surface a root counts.
        internal const float Margin = 0.05f, Depth = 0.75f;
        // At most this far past the rune's square, so a 0.5 m rune gets a bare square of about 1.5 m; bigger clumps rooted
        // farther out can still lean over its edges (the user, 2026-10-30: "Blades at the edges is fine"; at 0.75 m, test
        // 0.1.6: "can we reduce the grass removal to be slightly smaller?").
        // Measured reach without the cap: meadow grass 2.14 m, short meadow grass 1.42 m, vass 3.19 m (test 0.1.3).
        internal const float ReachCap = 0.5f;
        // Patches marked to be made again reach this far past the rune's square (more than any clutter's reach so far).
        private const float ResetReach = 2.5f;
        private static readonly Dictionary<ClutterSystem.Clutter, float> reach = new Dictionary<ClutterSystem.Clutter, float>();

        private struct Area { internal Vector3 Center, Side, Up, Normal; internal float Half; }

        private static readonly Dictionary<object, Area> areas = new Dictionary<object, Area>();
        private static Area[] list = new Area[0];
        internal static bool Hooked;
        // The cut is in (the transpiler patched in by Switch).
        internal static bool On { get; private set; }
        private static Harmony harmony;
        // Read when used: BepInEx loads PotatoPainter before FarLands, so a check in Awake never saw it (test 1.0.3-grass-b).
        private static bool GpuGrass => Chainloader.PluginInfos.ContainsKey("ru.ivest.farlands") || Chainloader.PluginInfos.ContainsKey("ru.ivest.steadyframe");
        // With FarLands each switch remakes all grass once, so the cut stays in this long after the last cut rune went
        // (walking past a few runes doesn't switch it back and forth). Test 1.0.3-grass-c: each switch about 9 ms.
        private const float Hold = 60f;
        private static float emptySince = -1f;
        private static bool broken;   // the game's clutter placement is laid out differently: never tried again

        // Every frame (Plugin.LateUpdate): out once no cut rune has been near for Hold seconds.
        internal static void Tick()
        {
            if (!On || areas.Count > 0) { emptySince = -1f; return; }
            if (emptySince < 0f) emptySince = Time.time;
            else if (Time.time - emptySince > Hold) Switch(false);
        }

        // Puts the cut in or takes it out.
        private static void Switch(bool on)
        {
            if (on == On || (on && broken)) return;
            var target = AccessTools.Method(typeof(ClutterSystem), "GenerateVegPatch");
            var tr = AccessTools.Method(typeof(Patch), "Transpiler");
            if (target == null || tr == null) { broken = true; Plugin.Log.LogWarning("Grass stays under ground paint: the game's clutter placement (ClutterSystem.GenerateVegPatch) wasn't found."); return; }
            if (harmony == null) harmony = new Harmony(Plugin.Id + ".grass");
            if (on)
            {
                Hooked = false;
                harmony.Patch(target, transpiler: new HarmonyMethod(tr));
                if (!Hooked) { broken = true; harmony.Unpatch(target, tr); return; }   // laid out differently: the transpiler logged why
            }
            else harmony.Unpatch(target, tr);
            On = on;
            var cs = ClutterSystem.instance;
            if (cs && GpuGrass && AskAgain())
            {
                // Cut in: they remake all grass the game's way themselves (BuildPass). Cut out: they don't remake what the
                // game built meanwhile, so it's remade here, once, for them to build.
                if (!on) cs.ResetGrass(Vector3.zero, float.MaxValue);
            }
            if (cs) foreach (var a in areas.Values) cs.ResetGrass(a.Center, a.Half + ResetReach);
        }

        // Makes FarLands / SteadyFrame look for other mods' grass patches again (each carries its own copy of GpuGrass).
        private static bool warned;
        private static bool AskAgain()
        {
            bool any = false;
            foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
            {
                System.Type t;
                try { t = asm.GetType("ValheimMods.Shared.GpuGrass", false); } catch { continue; }
                var f = t?.GetField("_foreignChecked", BindingFlags.Static | BindingFlags.NonPublic);
                if (f == null || f.FieldType != typeof(ClutterSystem)) continue;
                f.SetValue(null, null);
                any = true;
            }
            if (!any && !warned) { warned = true; Plugin.Log.LogWarning("FarLands or SteadyFrame couldn't be asked to look at the grass again: a change to cut grass shows from the next world load."); }
            return any;
        }

        // Leaves clutter out under this paint (key: the paint or the ghost), or brings it back with on = false.
        internal static void Set(object key, bool on, Frame f, float size)
        {
            if (areas.TryGetValue(key, out var old))
            {
                if (on && (old.Center - f.Center).sqrMagnitude < 1e-4f && Mathf.Abs(old.Half - size * 0.5f) < 1e-3f) return;
                areas.Remove(key); Reset(old);
            }
            if (on)
            {
                var a = new Area { Center = f.Center, Normal = f.Normal, Up = f.Up, Side = Vector3.Cross(f.Normal, f.Up), Half = size * 0.5f };
                areas[key] = a;
                list = areas.Values.ToArray();
                if (On) Reset(a); else Switch(true);   // Switch remakes every area's patches
            }
            list = areas.Values.ToArray();
        }

        internal static void Clear(object key)
        {
            if (!areas.TryGetValue(key, out var old)) return;
            areas.Remove(key); Reset(old);
            list = areas.Values.ToArray();
        }

        private static void Reset(Area a)
        {
            if (!On) return;   // nothing left out: nothing to remake
            if (!ClutterSystem.instance) return;   // leaving the world: nothing to remake
            ClutterSystem.instance.ResetGrass(a.Center, a.Half + ResetReach);
        }

        // Called by the game's clutter placement for every candidate root (patched in below).
        public static bool Hidden(Vector3 p, ClutterSystem.Clutter clutter)
        {
            var l = list;
            if (l.Length == 0) return false;
            float r = Reach(clutter);
            for (int i = 0; i < l.Length; i++)
            {
                var d = p - l[i].Center; float h = l[i].Half + r;
                if (d.sqrMagnitude > h * h * 2f + Depth * Depth) continue;
                if (Mathf.Abs(Vector3.Dot(d, l[i].Side)) <= h && Mathf.Abs(Vector3.Dot(d, l[i].Up)) <= h && Mathf.Abs(Vector3.Dot(d, l[i].Normal)) <= Depth)
                    return true;
            }
            return false;
        }

        // How far from its root a clutter can reach sideways at its largest: its drawn size (the instanced mesh at the
        // InstanceRenderer's scale, or the prefab's renderers) times its largest random scale, leaning by its largest tilt.
        private static float Reach(ClutterSystem.Clutter c)
        {
            if (c == null) return 0f;
            if (reach.TryGetValue(c, out var r)) return r;
            float side = 0f, height = 0f;
            var prefab = c.m_prefab;
            var ir = prefab ? prefab.GetComponent<InstanceRenderer>() : null;
            if (c.m_instanced && ir && ir.m_mesh)
            {
                var b = ir.m_mesh.bounds;
                side = Mathf.Max((Mathf.Abs(b.center.x) + b.extents.x) * Mathf.Abs(ir.m_scale.x), (Mathf.Abs(b.center.z) + b.extents.z) * Mathf.Abs(ir.m_scale.z));
                height = (b.center.y + b.extents.y) * Mathf.Abs(ir.m_scale.y);
            }
            else if (prefab)
            {
                foreach (var rr in prefab.GetComponentsInChildren<Renderer>(true))
                {
                    var b = rr.bounds; var o = prefab.transform.position;
                    side = Mathf.Max(side, Mathf.Abs(b.min.x - o.x), Mathf.Abs(b.max.x - o.x), Mathf.Abs(b.min.z - o.z), Mathf.Abs(b.max.z - o.z));
                    height = Mathf.Max(height, b.max.y - o.y);
                }
            }
            float scale = Mathf.Max(c.m_scaleMin, c.m_scaleMax, 0f);
            float tilt = Mathf.Clamp(Mathf.Max(Mathf.Abs(c.m_maxTilt), Mathf.Abs(c.m_minTilt)), 0f, 90f) * Mathf.Deg2Rad;
            r = Mathf.Min((side + height * Mathf.Sin(tilt)) * scale + Margin, ReachCap);
            reach[c] = r;
            return r;
        }

        private static class Patch
        {
            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                var code = instructions.ToList();
                var info = AccessTools.Method(typeof(ClutterSystem), "GetGroundInfo");
                var hidden = AccessTools.Method(typeof(Grass), nameof(Hidden));
                var ps = info?.GetParameters();
                int at = info == null ? -1 : code.FindIndex(c => c.Calls(info));
                // Expected: ldarg.0, ldloc candidate, ldloca ground point, ldloca normal, ldloca heightmap, ldloca biome, call,
                // brfalse skip, then ldloc clutter, ldfld Clutter.m_biome.
                bool ok = at >= 5 && ps != null && ps.Length == 5 && ps[1].ParameterType == typeof(Vector3).MakeByRefType()
                    && (code[at - 4].opcode == OpCodes.Ldloca_S || code[at - 4].opcode == OpCodes.Ldloca)
                    && at + 3 < code.Count && (code[at + 1].opcode == OpCodes.Brfalse || code[at + 1].opcode == OpCodes.Brfalse_S) && code[at + 1].operand is Label
                    && (code[at + 2].opcode == OpCodes.Ldloc_S || code[at + 2].opcode == OpCodes.Ldloc)
                    && code[at + 3].opcode == OpCodes.Ldfld && code[at + 3].operand is FieldInfo fi && fi.DeclaringType == typeof(ClutterSystem.Clutter);
                if (!ok)
                {
                    Plugin.Log.LogWarning("Grass stays under ground paint this session: the game's clutter placement isn't laid out as expected (ClutterSystem.GenerateVegPatch).");
                    return code;
                }
                var skip = (Label)code[at + 1].operand;
                var first = new CodeInstruction(OpCodes.Ldloc, code[at - 4].operand);
                first.labels.AddRange(code[at + 2].labels); code[at + 2].labels.Clear();
                code.InsertRange(at + 2, new[] { first, new CodeInstruction(OpCodes.Ldloc, code[at + 2].operand), new CodeInstruction(OpCodes.Call, hidden), new CodeInstruction(OpCodes.Brtrue, skip) });
                Hooked = true;
                return code;
            }
        }
    }
}
