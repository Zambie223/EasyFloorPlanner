using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kitchen;
using UnityEngine;
using UnityEngine.AI;

namespace EasyFloorPlanner
{
    /// <summary>
    /// Customer fixes for restaurants grown past vanilla's size (2026-12-08, from watching the
    /// user's 510-tile save; see the internal changelog). Both are host-only simulation changes.
    /// </summary>
    internal static class CustomerPathing
    {
#if DEBUG
        /// <summary>Observe mode's "vanilla" flag: both fixes off, for a before/after comparison.</summary>
        internal static bool TestVanilla;
#else
        private static bool TestVanilla => false;
#endif

        // ------------------------------------------------------------------ leaving customers

        /// <summary>
        /// Vanilla DespawnCustomerGroups deletes a leaving group once all its members are outside a
        /// fixed box: centre (0, 0, 0), size 20 x 10 x 20. Every vanilla layout fits inside it, so
        /// customers always walk out of the door first. In a grown restaurant, customers seated more
        /// than 10 tiles from the centre vanished at their seat the moment they started leaving (120
        /// of 177 in the user's save). This swaps the box for one that also covers the building plus
        /// <see cref="Margin"/> tiles, but only when the building reaches outside vanilla's box, so
        /// vanilla-sized restaurants are untouched. Leaving customers head for (-30, front door z)
        /// (CustomerView), so the box never reaches past x = <see cref="ExitX"/>; that point stays outside.
        /// </summary>
        [HarmonyPatch(typeof(DespawnCustomerGroups), "OnUpdate")]
        internal static class DespawnAreaPatch
        {
            private static readonly ConstructorInfo BoundsCtor = AccessTools.Constructor(typeof(Bounds), new[] { typeof(Vector3), typeof(Vector3) });

            private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
            {
                int replaced = 0;
                foreach (CodeInstruction ins in instructions)
                {
                    if (ins.opcode == OpCodes.Newobj && Equals(ins.operand, BoundsCtor))
                    {
                        replaced++;
                        yield return new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(ins);
                        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(CustomerPathing), nameof(DespawnArea)));
                        continue;
                    }
                    yield return ins;
                }
                if (replaced != 1)
                {
                    ModMain.LogWarning($"Leaving-customer area: expected one Bounds in DespawnCustomerGroups, found {replaced} (game changed?); "
                                       + (replaced == 0 ? "customers in a big restaurant may vanish at their seats." : "all were replaced."));
                }
            }
        }

        private const float Margin = 2f;
        private const float ExitX = -29.5f;

        private static readonly Func<GenericSystemBase, Bounds> LayoutBounds =
            AccessTools.MethodDelegate<Func<GenericSystemBase, Bounds>>(AccessTools.PropertyGetter(typeof(GenericSystemBase), "Bounds"));

        private static Bounds _lastArea;

        internal static Bounds DespawnArea(Vector3 centre, Vector3 size, DespawnCustomerGroups system)
        {
            var vanilla = new Bounds(centre, size);
            if (TestVanilla)
            {
                return vanilla;
            }
            try
            {
                Bounds building = LayoutBounds(system);
                if (building.size.x <= 0f || (vanilla.Contains(building.min) && vanilla.Contains(building.max)))
                {
                    return vanilla;
                }
                Bounds area = vanilla;
                area.Encapsulate(new Vector3(building.min.x - Margin, centre.y, building.min.z - Margin));
                area.Encapsulate(new Vector3(building.max.x + Margin, centre.y, building.max.z + Margin));
                if (area.min.x < ExitX)
                {
                    area.SetMinMax(new Vector3(ExitX, area.min.y, area.min.z), area.max);
                }
                if (area.center != _lastArea.center || area.size != _lastArea.size)
                {
                    _lastArea = area;
                    ModMain.Log($"Big restaurant: leaving customers now walk out past x {area.min.x:0.#} .. {area.max.x:0.#}, z {area.min.z:0.#} .. {area.max.z:0.#} "
                                + "before they despawn (vanilla: 10 tiles from the centre).");
                }
                return area;
            }
            catch (Exception e)
            {
                ModMain.LogWarning($"Leaving-customer area failed; using the game's: {e.Message}");
                return vanilla;
            }
        }

        // ------------------------------------------------------------------ buffet walking distance

        /// <summary>
        /// Finds the buffet with the shortest walk, on the tile grid over the navmesh, for choosing
        /// buffets in a big restaurant (CustomerOrderPerformance.PlanPrune). Vanilla picks the buffet
        /// nearest in a straight line, which can be far on foot with walls and solid rows of
        /// appliances, and for piecemeal orders (sundaes) it doesn't look at distance at all.
        ///
        /// Nodes are tile centres that lie on the navmesh (NavMesh.SamplePosition), joined to their
        /// 8 neighbours wherever the way between them is clear. Each choice is one search
        /// outwards from the customer that stops at the first buffet it reaches, so it's exact on the
        /// grid and needs no cache or time limit; a customer chooses about once per trip. The grid is
        /// rebuilt on a new day and, at night (when appliances move, e.g. practice mode), when it's
        /// over 10 s old; during the day the layout and appliances don't change.
        /// </summary>
        internal static class BuffetWalk
        {
            private const float NightMaxAge = 10f;

            /// <summary>Neighbouring tiles are joined when the walk between them is at most this many times the straight line (around a corner, not around a wall).</summary>
            private const float MaxDetour = 1.5f;

            private static int _minX, _minZ, _w, _h;
            private static Vector3[] _node;       // snapped position; x is NaN when the tile isn't walkable
            private static List<(int to, float cost)>[] _edges;
            private static float _builtAt = -1f;
            private static int _builtDay = -1;
            private static double _dayMs, _dayMaxMs;
            private static int _daySearches;

            // Search state, reused. A node's entries are valid only when its stamp is the current search's.
            private static float[] _dist;
            private static int[] _distStamp, _goal, _goalStamp;
            private static int _search;
            private static readonly MinHeap Heap = new MinHeap();

            /// <summary>Whether buffets are chosen by walking distance (restaurants grown past vanilla's size).</summary>
            public static bool Active => NavmeshAreaPatch.BigRestaurant && !TestVanilla;

            /// <summary>
            /// The index of the buffet front with the shortest walk from <paramref name="from"/> (the first
            /// one on ties, as in vanilla), or -1 when none can be reached or there's no grid; the caller
            /// then uses straight lines.
            /// </summary>
            public static int Nearest(Vector3 from, List<Vector3> fronts)
            {
                if (!EnsureGrid())
                {
                    return -1;
                }
                var watch = System.Diagnostics.Stopwatch.StartNew();
                int src = NodeNear(from), goals = 0;
                _search++;
                for (int i = 0; i < fronts.Count; i++)
                {
                    int n = NodeNear(fronts[i]);
                    if (n >= 0 && _goalStamp[n] != _search)
                    {
                        _goalStamp[n] = _search;
                        _goal[n] = i;
                        goals++;
                    }
                }
                int found = src < 0 || goals == 0 ? -1 : Search(src, stopAtGoal: true);
                double ms = watch.Elapsed.TotalMilliseconds;
                _dayMs += ms;
                _dayMaxMs = Math.Max(_dayMaxMs, ms);
                _daySearches++;
                return found < 0 ? -1 : _goal[found];
            }

            /// <summary>Forget everything (the navmesh area was rebuilt).</summary>
            public static void Invalidate() => _builtAt = -1f;

            private static bool EnsureGrid()
            {
                float now = UnityEngine.Time.realtimeSinceStartup;
                bool stale = _builtAt < 0f || _builtDay != GameInfo.CurrentDay
                             || (GameInfo.IsPreparationTime && now - _builtAt > NightMaxAge);
                if (!stale)
                {
                    return _node != null;
                }
                LogUse();
                _builtAt = now;
                _builtDay = GameInfo.CurrentDay;
                try
                {
                    BuildGrid();
                }
                catch (Exception e)
                {
                    _node = null;
                    ModMain.LogWarning($"Buffet walking distances unavailable; using straight lines: {e.Message}");
                }
                return _node != null;
            }

            /// <summary>Logs and clears the count and cost of the searches since the last call.</summary>
            internal static void LogUse()
            {
                if (_daySearches > 0)
                {
                    ModMain.Log($"Buffet walking distances: {_daySearches} choice(s), {_dayMs:0.0} ms in all, {_dayMaxMs:0.00} ms at most.");
                }
                _dayMs = _dayMaxMs = 0;
                _daySearches = 0;
            }

            private static void BuildGrid()
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                Bounds area = NavmeshAreaPatch.Area;
                _minX = Mathf.FloorToInt(area.min.x);
                _minZ = Mathf.FloorToInt(area.min.z);
                _w = Mathf.CeilToInt(area.max.x) - _minX + 1;
                _h = Mathf.CeilToInt(area.max.z) - _minZ + 1;
                int count = _w * _h;
                var node = new Vector3[count];
                _edges = new List<(int, float)>[count];
                _dist = new float[count];
                _distStamp = new int[count];
                _goal = new int[count];
                _goalStamp = new int[count];
                _search = 0;
                int walkable = 0;
                for (int i = 0; i < count; i++)
                {
                    var centre = new Vector3(_minX + i % _w, 0f, _minZ + i / _w);
                    if (NavMesh.SamplePosition(centre, out NavMeshHit hit, 0.45f, NavMesh.AllAreas))
                    {
                        node[i] = hit.position;
                        walkable++;
                    }
                    else
                    {
                        node[i] = new Vector3(float.NaN, 0f, float.NaN);
                    }
                }
                // Half the neighbours (E, NE, N, NW) from each tile covers every pair once.
                int[] dx = { 1, 1, 0, -1 }, dz = { 0, 1, 1, 1 };
                int links = 0, checkedByPath = 0, joinedByPath = 0;
                var path = new NavMeshPath();
                for (int i = 0; i < count; i++)
                {
                    if (float.IsNaN(node[i].x))
                    {
                        continue;
                    }
                    int x = i % _w, z = i / _w;
                    for (int k = 0; k < 4; k++)
                    {
                        int nx = x + dx[k], nz = z + dz[k];
                        if (nx < 0 || nx >= _w || nz >= _h)
                        {
                            continue;
                        }
                        int j = nz * _w + nx;
                        if (float.IsNaN(node[j].x))
                        {
                            continue;
                        }
                        float cost = Vector3.Distance(node[i], node[j]);
                        if (NavMesh.Raycast(node[i], node[j], out _, NavMesh.AllAreas))
                        {
                            // NavMesh.Raycast also reports a hit when it runs exactly along a seam between
                            // navmesh polygons (one open aisle in the user's save was cut into four
                            // pieces), so ask for a real path before calling two tiles unconnected.
                            checkedByPath++;
                            float walk = ShortWalk(node[i], node[j], path);
                            if (walk > cost * MaxDetour)
                            {
                                continue;
                            }
                            cost = walk;
                            joinedByPath++;
                        }
                        (_edges[i] ??= new List<(int, float)>()).Add((j, cost));
                        (_edges[j] ??= new List<(int, float)>()).Add((i, cost));
                        links++;
                    }
                }
                _node = node;
                ModMain.Log($"Buffet walking distances: grid {_w} x {_h}, {walkable} walkable tiles, {links} links ({joinedByPath} of {checkedByPath} doubtful ones confirmed), built in {watch.Elapsed.TotalMilliseconds:0.0} ms.");
            }

            /// <summary>Length of the navmesh path between two points, or +inf when there isn't a complete one.</summary>
            private static float ShortWalk(Vector3 from, Vector3 to, NavMeshPath path)
            {
                if (!NavMesh.CalculatePath(from, to, NavMesh.AllAreas, path) || path.status != NavMeshPathStatus.PathComplete)
                {
                    return float.PositiveInfinity;
                }
                Vector3[] corners = path.corners;
                float length = 0f;
                for (int i = 1; i < corners.Length; i++)
                {
                    length += Vector3.Distance(corners[i - 1], corners[i]);
                }
                return length;
            }

            private static int NodeNear(Vector3 p)
            {
                int x = Mathf.RoundToInt(p.x) - _minX, z = Mathf.RoundToInt(p.z) - _minZ;
                int best = -1;
                float bestD = float.MaxValue;
                for (int ox = -1; ox <= 1; ox++)
                {
                    for (int oz = -1; oz <= 1; oz++)
                    {
                        int nx = x + ox, nz = z + oz;
                        if (nx < 0 || nx >= _w || nz < 0 || nz >= _h)
                        {
                            continue;
                        }
                        int i = nz * _w + nx;
                        if (float.IsNaN(_node[i].x))
                        {
                            continue;
                        }
                        float d = (_node[i] - p).sqrMagnitude + (ox == 0 && oz == 0 ? 0f : 0.01f);
                        if (d < bestD)
                        {
                            bestD = d;
                            best = i;
                        }
                    }
                }
                return best;
            }

            /// <summary>Dijkstra from <paramref name="src"/>; returns the first goal node reached, or -1.</summary>
            private static int Search(int src, bool stopAtGoal)
            {
                Heap.Clear();
                _dist[src] = 0f;
                _distStamp[src] = _search;
                Heap.Push(0f, src);
                while (Heap.Count > 0)
                {
                    (float d, int u) = Heap.Pop();
                    if (d > _dist[u])
                    {
                        continue;
                    }
                    if (stopAtGoal && _goalStamp[u] == _search)
                    {
                        return u;
                    }
                    if (_edges[u] == null)
                    {
                        continue;
                    }
                    foreach ((int v, float cost) in _edges[u])
                    {
                        float nd = d + cost;
                        if (_distStamp[v] != _search || nd < _dist[v])
                        {
                            _dist[v] = nd;
                            _distStamp[v] = _search;
                            Heap.Push(nd, v);
                        }
                    }
                }
                return -1;
            }

#if DEBUG
            /// <summary>Grid walking distance from one point to each front (observe mode); NaN when unknown.</summary>
            internal static float[] TestDistances(Vector3 from, List<Vector3> fronts)
            {
                var result = new float[fronts.Count];
                int src = EnsureGrid() ? NodeNear(from) : -1;
                if (src >= 0)
                {
                    _search++;
                    Search(src, stopAtGoal: false);
                }
                for (int i = 0; i < result.Length; i++)
                {
                    int n = src >= 0 ? NodeNear(fronts[i]) : -1;
                    result[i] = n < 0 || _distStamp[n] != _search ? float.NaN : _dist[n];
                }
                return result;
            }
#endif

            private sealed class MinHeap
            {
                private readonly List<(float key, int value)> _items = new List<(float, int)>();
                public int Count => _items.Count;

                public void Clear() => _items.Clear();

                public void Push(float key, int value)
                {
                    _items.Add((key, value));
                    int i = _items.Count - 1;
                    while (i > 0)
                    {
                        int parent = (i - 1) / 2;
                        if (_items[parent].key <= key)
                        {
                            break;
                        }
                        _items[i] = _items[parent];
                        i = parent;
                    }
                    _items[i] = (key, value);
                }

                public (float key, int value) Pop()
                {
                    (float, int) top = _items[0];
                    (float key, int value) last = _items[_items.Count - 1];
                    _items.RemoveAt(_items.Count - 1);
                    if (_items.Count > 0)
                    {
                        int i = 0;
                        while (true)
                        {
                            int l = 2 * i + 1, r = l + 1, m = i;
                            float mk = last.key;
                            if (l < _items.Count && _items[l].key < mk)
                            {
                                m = l;
                                mk = _items[l].key;
                            }
                            if (r < _items.Count && _items[r].key < mk)
                            {
                                m = r;
                            }
                            if (m == i)
                            {
                                break;
                            }
                            _items[i] = _items[m];
                            i = m;
                        }
                        _items[i] = last;
                    }
                    return top;
                }
            }
        }
    }
}
