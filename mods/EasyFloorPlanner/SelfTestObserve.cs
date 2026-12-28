#if DEBUG
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using Kitchen;
using Unity.Entities;
using UnityEngine;
using UnityEngine.AI;

namespace EasyFloorPlanner
{
    /// <summary>
    /// DEBUG BUILDS ONLY. Observe mode (selftest.flag line "observe=&lt;slot&gt;", added 2026-12-08):
    /// loads a real full-save slot the way vanilla's "load previous save" popup does, starts the
    /// day, and records every customer until night (or ObserveMinutes), with no edits and no checks.
    /// Saves stay blocked (SaveGuard), so the slot is never written.
    ///
    /// Options (2026-12-27): "observeDesk=&lt;s&gt;" completes the restaurant's booking desk every s
    /// seconds through vanilla's own systems (it only skips the player holding the button), and
    /// "observeVanilla" turns the customer pathing fixes off for a comparison run.
    ///
    /// Output, next to the shots folder:
    ///   observe-legs.csv       one line per walk of each customer (to the table, to a buffet, back,
    ///                          out), followed every frame: the shortest path at the start, the
    ///                          distance walked, arrival, longest standstill, re-paths, warps, jumps;
    ///   observe-choices.csv    one line per buffet pick: the walk to the picked buffet against the
    ///                          shortest walk to any buffet that had the item;
    ///   observe-customers.csv  per customer, four times a second: status, position, target, path;
    ///   observe-events.csv     stuck re-paths and stuck warps (CustomerView.CheckForStuck), position
    ///                          snaps (CustomerView.SetPosition), jumps, desk rings, despawns;
    ///   observe-crowd.csv      once a second: time of day, customers, scheduled customers, frame time;
    ///   observe-navmesh.txt    the navmesh triangulation, observe-map.csv appliances and door.
    /// </summary>
    public partial class SelfTestDriver
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private static readonly AccessTools.FieldRef<CustomerView, NavMeshAgent> ObsAgent = AccessTools.FieldRefAccess<CustomerView, NavMeshAgent>("Agent");
        private static readonly AccessTools.FieldRef<CustomerView, CustomerView.ViewData> ObsData = AccessTools.FieldRefAccess<CustomerView, CustomerView.ViewData>("Data");

        private static StreamWriter _obsLegs, _obsChoices, _obsCustomers, _obsEvents, _obsCrowd;
        private static float _obsStart = -1f, _obsNextSample, _obsNextCrowd, _obsNextShot, _obsNextRing;
        private static int _obsShots, _obsWarps, _obsRepaths, _obsSnaps, _obsJumps, _obsRings, _obsFrames;
        private static float _obsWorstFrame;
        private static bool _obsRestoreManual, _obsAgentLogged;
        private static readonly Dictionary<Entity, Walk> _walks = new Dictionary<Entity, Walk>();
        private static readonly Dictionary<int, Walk> _walksByView = new Dictionary<int, Walk>();
        private static readonly List<Entity> _gone = new List<Entity>();
        private static NavMeshPath _obsPath;
        private static Harmony _obsHarmony;

        private static float ObsTime => UnityEngine.Time.realtimeSinceStartup - _obsStart;

        private Action[] ObserveSteps() => new Action[] { ObsSetup, ObsStartDay, ObsWaitDay, ObsWatch, ObsEnd };

        private bool LoadObservedSlot(int slot)
        {
            foreach (Entity e in AllWith<CLocationChoice>())
            {
                CLocationChoice c = EntityManager.GetComponentData<CLocationChoice>(e);
                if (c.Slot != slot)
                {
                    continue;
                }
                if (c.State != SaveState.Loaded)
                {
                    Fail($"slot {slot} has no loadable save (state {c.State}).");
                    Finish();
                    return false;
                }
                // What ActivateFullSavePopup does when the player accepts "load previous save".
                Set(new SSelectedLocation { Valid = true, Selected = c });
                Entity t = EntityManager.CreateEntity(typeof(SPerformSceneTransition), typeof(CDoNotPersist));
                EntityManager.SetComponentData(t, new SPerformSceneTransition { NextScene = SceneType.LoadFullAutosave });
                Log($"observe: loading slot {slot} ('{c.RestaurantName}', day {c.Day}).");
                return true;
            }
            Fail($"observe: HQ has no location for slot {slot}.");
            Finish();
            return false;
        }

        private void ObsSetup()
        {
            string dir = Path.GetDirectoryName(SelfTest.ShotDir.TrimEnd('\\', '/'));
            _obsPath = new NavMeshPath();
            CustomerPathing.TestVanilla = SelfTest.ObserveVanilla;
            _obsLegs = Open(dir, "observe-legs.csv", "customer,view,group,kind,t0,tArrive,t1,sx,sz,tx,tz,ex,ez,shortest,pathStatus,walked,maxStill,repaths,warps,jumps,offMesh,endReason");
            _obsChoices = Open(dir, "observe-choices.csv", "t,customer,x,z,candidates,pickX,pickZ,pickWalk,bestX,bestZ,bestWalk,straightX,straightZ,straightWalk,gridPick,gridBest,retarget");
            _obsCustomers = Open(dir, "observe-customers.csv", "t,customer,view,group,status,kind,x,z,simX,simZ,tx,tz,enabled,onMesh,pending,pathStatus,speed,seatX,seatZ");
            _obsCrowd = Open(dir, "observe-crowd.csv", "t,timeOfDay,scheduled,customers,walking,toTable,toBuffet,returning,leaving,queueing,frames,worstFrameMs");
            _obsEvents = Open(dir, "observe-events.csv", "t,kind,view,x,z,toX,toZ,tx,tz,detail");

            NavMeshTriangulation tri = NavMesh.CalculateTriangulation();
            using (var w = new StreamWriter(Path.Combine(dir, "observe-navmesh.txt")))
            {
                w.WriteLine($"{tri.vertices.Length} {tri.indices.Length}");
                foreach (Vector3 v in tri.vertices)
                {
                    w.WriteLine(string.Format(Inv, "{0:0.###} {1:0.###}", v.x, v.z));
                }
                for (int i = 0; i < tri.indices.Length; i += 3)
                {
                    w.WriteLine($"{tri.indices[i]} {tri.indices[i + 1]} {tri.indices[i + 2]}");
                }
            }
            using (var w = new StreamWriter(Path.Combine(dir, "observe-map.csv")))
            {
                w.WriteLine("kind,x,z,id");
                Vector3 door = GetFrontDoor(), outside = GetFrontDoor(get_external_tile: true);
                w.WriteLine(string.Format(Inv, "door,{0:0.00},{1:0.00},0", door.x, door.z));
                w.WriteLine(string.Format(Inv, "doorOutside,{0:0.00},{1:0.00},0", outside.x, outside.z));
                foreach (Entity e in AllWith<CAppliance>())
                {
                    if (!HasComponent<CPosition>(e))
                    {
                        continue;
                    }
                    string kind = HasComponent<CApplianceChair>(e) ? "chair" : HasComponent<CApplianceTable>(e) ? "table" : "appliance";
                    Vector3 p = Pos(e);
                    w.WriteLine(string.Format(Inv, "{0},{1:0.00},{2:0.00},{3}", kind, p.x, p.z, EntityManager.GetComponentData<CAppliance>(e).ID));
                }
            }
            Log($"observe: navmesh {tri.vertices.Length} vertices, {tri.indices.Length / 3} triangles; front door {GetFrontDoor()}; "
                + $"path budget {NavMesh.pathfindingIterationsPerFrame} per frame; pathing fixes {(SelfTest.ObserveVanilla ? "OFF" : "on")}.");
            foreach (Entity e in AllWith<CAccelerateTimeAfterDuration>())
            {
                CTakesDuration d = HasComponent<CTakesDuration>(e) ? EntityManager.GetComponentData<CTakesDuration>(e) : default;
                Log($"observe: booking desk at {Pos(e)}: takes {d.Total:0.##} s, manual {d.Manual}, locked {d.IsLocked}.");
            }

            _obsHarmony = new Harmony(ModMain.Id + ".observe");
            _obsHarmony.Patch(AccessTools.Method(typeof(CustomerView), "CheckForStuck"),
                prefix: new HarmonyMethod(typeof(SelfTestDriver), nameof(ObsStuckPrefix)),
                postfix: new HarmonyMethod(typeof(SelfTestDriver), nameof(ObsStuckPostfix)));
            _obsHarmony.Patch(AccessTools.Method(typeof(CustomerView), nameof(CustomerView.SetPosition)),
                prefix: new HarmonyMethod(typeof(SelfTestDriver), nameof(ObsSetPositionPrefix)));
            CustomerOrderPerformance.TestChoice = ObsChoice;
            Shot("obs-00-loaded");
        }

        private static StreamWriter Open(string dir, string name, string header)
        {
            var w = new StreamWriter(Path.Combine(dir, name), false, System.Text.Encoding.UTF8, 1 << 16);
            w.WriteLine(header);
            return w;
        }

        private void ObsStartDay()
        {
            if (Has<SIsDayTime>())
            {
                return;
            }
            if (StepElapsed > 90f)
            {
                Fail("observe: couldn't start the day within 90 s");
                return;
            }
            ClearPostBlockers();
            PickFirstCardInOpenChoices();
            bool blockedByPopup = TryGetSingleton(out SStartDayWarnings w) && (w.PopupsOpen.IsBlocking() || w.PostUnopened.IsBlocking());
            if (Time.IsPaused || blockedByPopup)
            {
                if (StepElapsed >= _pausedLogs * 5f)
                {
                    _pausedLogs++;
                    Log($"PAUSED #{_pausedLogs}: a popup is open (IsPaused={Time.IsPaused}; popups={w.PopupsOpen}, post={w.PostUnopened}); waiting for it to close.");
                    Shot($"paused-{_pausedLogs}");
                }
                Retry(0.5f);
                return;
            }
            Set<StartNewDay.STriggerStartDay>();
            Log("observe: triggered start of day.");
        }

        private void ObsWaitDay()
        {
            if (Has<SIsDayTime>())
            {
                _obsStart = UnityEngine.Time.realtimeSinceStartup;
                _obsNextSample = _obsNextCrowd = _obsNextShot = _obsStart;
                _obsNextRing = _obsStart + 5f;
                Log($"observe: day {(TryGetSingleton(out SDay d) ? d.Day : -1)} started; recording.");
                return;
            }
            if (StepElapsed > 30f)
            {
                Fail("observe: day didn't start within 30 s");
                return;
            }
            Retry(0.5f);
        }

        private void ObsWatch()
        {
            if (_obsStart < 0f)
            {
                return;
            }
            float t = ObsTime;
            if (Has<SIsNightTime>() && t > 10f)
            {
                Log($"observe: night after {t:0} s; recording stopped.");
                Shot("obs-night");
                return;
            }
            if (t > SelfTest.ObserveMinutes * 60f)
            {
                Log($"observe: time limit ({SelfTest.ObserveMinutes:0} min) reached during the day.");
                return;
            }
            float now = UnityEngine.Time.realtimeSinceStartup;
            try
            {
                RingDesk(now);
                bool sample = now >= _obsNextSample;
                if (sample)
                {
                    _obsNextSample = now + 0.25f;
                }
                TrackCustomers(t, sample);
            }
            catch (Exception e)
            {
                Log($"observe: tracking failed: {e}");
            }
            if (now >= _obsNextShot)
            {
                _obsNextShot = now + 20f;
                Shot($"obs-{++_obsShots:00}");
            }
            Retry(0f); // every frame
        }

        private void ObsEnd()
        {
            _obsHarmony?.UnpatchSelf();
            CustomerOrderPerformance.TestChoice = null;
            CustomerPathing.TestVanilla = false;
            foreach (KeyValuePair<Entity, Walk> w in _walks)
            {
                EndLeg(w.Value, ObsTime, "recordingEnded");
            }
            Log($"observe: {_walks.Count} customer(s) still present at the end.");
            _walks.Clear();
            _walksByView.Clear();
            foreach (StreamWriter w in new[] { _obsLegs, _obsChoices, _obsCustomers, _obsEvents, _obsCrowd })
            {
                w?.Dispose();
            }
            _obsLegs = _obsChoices = _obsCustomers = _obsEvents = _obsCrowd = null;
            CustomerPathing.BuffetWalk.LogUse();
            Log($"observe: {_obsRepaths} stuck re-paths, {_obsWarps} stuck warps, {_obsSnaps} position snaps, {_obsJumps} jumps, {_obsRings} desk rings.");
        }

        /// <summary>
        /// Completes the booking desk without a player. For one frame the desk counts down by itself
        /// (Manual off, almost no time left), so vanilla's UpdateTakesDuration finishes it and
        /// BringNextCustomerAfterDuration skips to the next arrival exactly as after a real use.
        /// </summary>
        private void RingDesk(float now)
        {
            if (_obsRestoreManual)
            {
                _obsRestoreManual = false;
                foreach (Entity e in AllWith<CAccelerateTimeAfterDuration>())
                {
                    CTakesDuration d = EntityManager.GetComponentData<CTakesDuration>(e);
                    d.Manual = true;
                    EntityManager.SetComponentData(e, d);
                }
            }
            if (SelfTest.ObserveDeskEvery <= 0f || now < _obsNextRing || Time.IsPaused
                || !TryGetSingleton(out STime time) || time.TimeOfDay >= 1f)
            {
                return;
            }
            _obsNextRing = now + SelfTest.ObserveDeskEvery;
            foreach (Entity e in AllWith<CAccelerateTimeAfterDuration>())
            {
                CTakesDuration d = EntityManager.GetComponentData<CTakesDuration>(e);
                if (d.IsLocked || !d.Manual)
                {
                    continue;
                }
                d.Manual = false;
                d.Active = true;
                d.Remaining = 0.0001f;
                EntityManager.SetComponentData(e, d);
                _obsRestoreManual = true;
                _obsRings++;
                _obsEvents.WriteLine(string.Format(Inv, "{0:0.00},ring,0,{1:0.00},{2:0.00},0,0,0,0,timeOfDay {3:0.0000}", ObsTime, Pos(e).x, Pos(e).z, time.TimeOfDay));
                return; // one desk at a time, like one player
            }
        }

        private static readonly (Type type, string name)[] GroupStatuses =
        {
            (typeof(CGroupArrive), "Arrive"), (typeof(CGroupQueue), "Queue"), (typeof(CGroupWaitingForTable), "WaitingForTable"),
            (typeof(CGroupGoingToTable), "GoingToTable"), (typeof(CGroupAtWaitingTable), "AtWaitingTable"),
            (typeof(CGroupChoosingOrder), "ChoosingOrder"), (typeof(CGroupReadyToOrder), "ReadyToOrder"),
            (typeof(CGroupAwaitingOrder), "AwaitingOrder"), (typeof(CGroupEating), "Eating"), (typeof(CGroupAwaitingExtra), "AwaitingExtra"),
            (typeof(CGroupWait), "Wait"), (typeof(CGroupStartLeaving), "StartLeaving"), (typeof(CGroupLeaving), "Leaving"),
        };

        private string GroupStatus(Entity g)
        {
            var parts = new List<string>();
            foreach ((Type type, string name) in GroupStatuses)
            {
                if (EntityManager.HasComponent(g, ComponentType.ReadOnly(type)))
                {
                    parts.Add(name);
                }
            }
            return parts.Count == 0 ? "None" : string.Join("+", parts);
        }

        /// <summary>One customer, and the walk it's on now.</summary>
        private sealed class Walk
        {
            public string Id;
            public int ViewId, Group;
            public CustomerView View;
            public Vector3 Last;
            // The current walk ("leg").
            public string Kind;
            public Vector3 Start, Target;
            public float T0, Arrive, Shortest, Walked, StillSince, MaxStill;
            public Vector3 StillAt;
            public string PathStatus;
            public int Repaths, Warps, Jumps, OffMesh;
        }

        private static NavMeshQueryFilter FilterOf(NavMeshAgent a) =>
            new NavMeshQueryFilter { agentTypeID = a != null ? a.agentTypeID : 0, areaMask = a != null ? a.areaMask : NavMesh.AllAreas };

        /// <summary>Length of the shortest navmesh path, or NaN; the status goes to <paramref name="status"/>.</summary>
        private static float PathLength(Vector3 from, Vector3 to, NavMeshQueryFilter filter, out string status)
        {
            // The exit point lies on the edge of the walkable area; agents go to the nearest walkable point.
            if (NavMesh.SamplePosition(to, out NavMeshHit near, 2f, filter))
            {
                to = near.position;
            }
            if (!NavMesh.CalculatePath(from, to, filter, _obsPath))
            {
                status = "None";
                return float.NaN;
            }
            status = _obsPath.status.ToString();
            Vector3[] c = _obsPath.corners;
            float len = 0f;
            for (int i = 1; i < c.Length; i++)
            {
                len += Vector3.Distance(c[i - 1], c[i]);
            }
            return len;
        }

        private void TrackCustomers(float t, bool sample)
        {
            float dt = UnityEngine.Time.deltaTime;
            _obsFrames++;
            _obsWorstFrame = Mathf.Max(_obsWorstFrame, UnityEngine.Time.unscaledDeltaTime);
            Dictionary<ViewIdentifier, IObjectView> views = World.GetExistingSystem<EntityViewManager>().EntityViews;
            int customers = 0, walking = 0, toTable = 0, toBuffet = 0, returning = 0, leavingCount = 0, queueing = 0;
            foreach (Entity c in AllWith<CCustomer>())
            {
                if (!HasComponent<CPosition>(c) || !HasComponent<CBelongsToGroup>(c) || !HasComponent<CLinkedView>(c)
                    || !views.TryGetValue(EntityManager.GetComponentData<CLinkedView>(c).Identifier, out IObjectView ov)
                    || ov == null || ov.GameObject == null)
                {
                    continue;
                }
                Entity g = EntityManager.GetComponentData<CBelongsToGroup>(c).Group;
                string status = g != Entity.Null && EntityManager.Exists(g) ? GroupStatus(g) : "NoGroup";
                bool leaving = HasComponent<CCustomerLeaving>(c), buffet = HasComponent<CGoingToBuffet>(c);
                if (!_walks.TryGetValue(c, out Walk w))
                {
                    CustomerView view = ov.GameObject.GetComponentInChildren<CustomerView>();
                    if (view == null)
                    {
                        continue;
                    }
                    w = new Walk { Id = $"{c.Index}.{c.Version}", View = view, ViewId = view.GetInstanceID(), Group = g.Index, Last = view.transform.position };
                    _walks[c] = w;
                    _walksByView[w.ViewId] = w;
                }
                if (w.View == null)
                {
                    continue;
                }
                NavMeshAgent a = ObsAgent(w.View);
                if (!_obsAgentLogged && a != null)
                {
                    _obsAgentLogged = true;
                    Log($"observe: customer agent type {a.agentTypeID}, radius {a.radius:0.##}, speed {a.speed:0.##}, avoidance {a.obstacleAvoidanceType}, "
                        + $"priority {a.avoidancePriority}, auto braking {a.autoBraking}, area mask {a.areaMask}.");
                }
                CustomerView.ViewData d = ObsData(w.View);
                Vector3 p = w.View.transform.position;
                customers++;
                bool queue = status.Contains("Queue");
                string kind = !d.IsMoving ? null : leaving ? "leave" : buffet ? "buffet" : queue ? "queue" : status.Contains("GoingToTable") ? "table" : "return";
                // A walk is one target: the status can change on the way (a group counts as seated when
                // it's within a tile), and the view gets a new target a frame after the status changes.
                if (kind == null ? w.Kind != null : w.Kind == null || (d.MoveTarget - w.Target).sqrMagnitude > 0.01f)
                {
                    EndLeg(w, t, kind == null ? "stopped" : kind == w.Kind ? "retarget" : "next:" + kind);
                    if (kind != null)
                    {
                        w.Kind = kind;
                        w.Start = p;
                        w.Last = p;
                        w.Target = d.MoveTarget;
                        w.T0 = t;
                        w.Arrive = -1f;
                        w.Walked = w.MaxStill = 0f;
                        w.StillAt = p;
                        w.StillSince = t;
                        w.Repaths = w.Warps = w.Jumps = w.OffMesh = 0;
                        w.Shortest = PathLength(p, d.MoveTarget, FilterOf(a), out w.PathStatus);
                    }
                }
                bool onMesh = a != null && a.enabled && a.isOnNavMesh;
                if (w.Kind != null)
                {
                    float step = Vector3.Distance(p, w.Last);
                    float speed = a != null ? a.speed : 2f;
                    if (step > speed * Mathf.Max(dt, UnityEngine.Time.unscaledDeltaTime) * 1.5f + 0.3f)
                    {
                        w.Jumps++;
                        _obsJumps++;
                        _obsEvents.WriteLine(string.Format(Inv, "{0:0.00},jump,{1},{2:0.00},{3:0.00},{4:0.00},{5:0.00},{6:0.00},{7:0.00},{8}", t, w.ViewId, w.Last.x, w.Last.z, p.x, p.z, w.Target.x, w.Target.z, w.Kind));
                    }
                    if (w.Arrive < 0f)
                    {
                        w.Walked += step;
                        if ((p - w.StillAt).sqrMagnitude > 0.25f * 0.25f)
                        {
                            w.StillAt = p;
                            w.StillSince = t;
                        }
                        w.MaxStill = Mathf.Max(w.MaxStill, t - w.StillSince);
                        if (new Vector2(p.x - w.Target.x, p.z - w.Target.z).magnitude <= d.StoppingDistance + 0.1f)
                        {
                            w.Arrive = t;
                        }
                        else
                        {
                            walking++;
                        }
                    }
                    if (a != null && a.enabled && !NavMesh.SamplePosition(p, out NavMeshHit _, 0.4f, FilterOf(a)))
                    {
                        w.OffMesh++;
                    }
                    switch (w.Kind)
                    {
                        case "table": toTable++; break;
                        case "buffet": toBuffet++; break;
                        case "return": returning++; break;
                        case "leave": leavingCount++; break;
                        case "queue": queueing++; break;
                    }
                }
                w.Last = p;
                if (sample)
                {
                    Vector3 sim = Pos(c), seat = new Vector3(float.NaN, 0f, float.NaN);
                    if (g != Entity.Null && EntityManager.Exists(g) && HasComponent<CAssignedTable>(g))
                    {
                        Entity te = EntityManager.GetComponentData<CAssignedTable>(g).Table;
                        if (te != Entity.Null && EntityManager.Exists(te) && HasComponent<CPosition>(te))
                        {
                            seat = Pos(te);
                        }
                    }
                    _obsCustomers.WriteLine(string.Format(Inv, "{0:0.00},{1},{2},{3},{4},{5},{6:0.00},{7:0.00},{8:0.00},{9:0.00},{10:0.00},{11:0.00},{12},{13},{14},{15},{16:0.00},{17:0.00},{18:0.00}",
                        t, w.Id, w.ViewId, w.Group, status, kind ?? "-", p.x, p.z, sim.x, sim.z, d.MoveTarget.x, d.MoveTarget.z, a != null && a.enabled ? 1 : 0, onMesh ? 1 : 0,
                        onMesh && a.pathPending ? 1 : 0, onMesh ? a.pathStatus.ToString() : "-", onMesh ? a.velocity.magnitude : 0f, seat.x, seat.z));
                }
            }
            _gone.Clear();
            foreach (KeyValuePair<Entity, Walk> w in _walks)
            {
                if (!EntityManager.Exists(w.Key))
                {
                    _gone.Add(w.Key);
                }
            }
            foreach (Entity e in _gone)
            {
                Walk w = _walks[e];
                _obsEvents.WriteLine(string.Format(Inv, "{0:0.00},gone,{1},{2:0.00},{3:0.00},0,0,{4:0.00},{5:0.00},{6}", t, w.ViewId, w.Last.x, w.Last.z, w.Target.x, w.Target.z, w.Kind ?? "-"));
                EndLeg(w, t, "gone");
                _walks.Remove(e);
                _walksByView.Remove(w.ViewId);
            }
            if (sample && UnityEngine.Time.realtimeSinceStartup >= _obsNextCrowd)
            {
                _obsNextCrowd = UnityEngine.Time.realtimeSinceStartup + 1f;
                float tod = TryGetSingleton(out STime time) ? time.TimeOfDayUnbounded : -1f;
                _obsCrowd.WriteLine(string.Format(Inv, "{0:0.0},{1:0.0000},{2},{3},{4},{5},{6},{7},{8},{9},{10},{11:0.0}",
                    t, tod, AllWith<CScheduledCustomer>().Count, customers, walking, toTable, toBuffet, returning, leavingCount, queueing, _obsFrames, _obsWorstFrame * 1000f));
                _obsFrames = 0;
                _obsWorstFrame = 0f;
            }
        }

        private static void EndLeg(Walk w, float t, string reason)
        {
            if (w.Kind == null)
            {
                return;
            }
            _obsLegs.WriteLine(string.Format(Inv, "{0},{1},{2},{3},{4:0.00},{5:0.00},{6:0.00},{7:0.00},{8:0.00},{9:0.00},{10:0.00},{11:0.00},{12:0.00},{13:0.00},{14},{15:0.00},{16:0.00},{17},{18},{19},{20},{21}",
                w.Id, w.ViewId, w.Group, w.Kind, w.T0, w.Arrive, t, w.Start.x, w.Start.z, w.Target.x, w.Target.z, w.Last.x, w.Last.z,
                w.Shortest, w.PathStatus, w.Walked, w.MaxStill, w.Repaths, w.Warps, w.Jumps, w.OffMesh, reason));
            w.Kind = null;
        }

        /// <summary>
        /// Checks a buffet pick against Unity's own shortest paths (not the grid the pick was made
        /// with): the pick, and the 8 nearest candidates by grid walk plus the 3 nearest in a straight line.
        /// </summary>
        private static void ObsChoice(Entity customer, Vector3 from, List<Vector3> fronts, int pick)
        {
            if (_obsChoices == null || !_walks.TryGetValue(customer, out Walk w) || w.View == null)
            {
                return;
            }
            NavMeshQueryFilter filter = FilterOf(ObsAgent(w.View));
            float[] grid = CustomerPathing.BuffetWalk.TestDistances(from, fronts);
            var order = new List<int>();
            for (int i = 0; i < fronts.Count; i++)
            {
                order.Add(i);
            }
            order.Sort((x, y) => (fronts[x] - from).sqrMagnitude.CompareTo((fronts[y] - from).sqrMagnitude));
            int straight = order[0];
            var check = new HashSet<int> { pick };
            for (int i = 0; i < 3 && i < order.Count; i++)
            {
                check.Add(order[i]);
            }
            order.Sort((x, y) => (float.IsNaN(grid[x]) ? 1e9f : grid[x]).CompareTo(float.IsNaN(grid[y]) ? 1e9f : grid[y]));
            for (int i = 0; i < 8 && i < order.Count; i++)
            {
                check.Add(order[i]);
            }
            int best = -1;
            float bestLen = float.PositiveInfinity, pickLen = float.NaN, straightLen = float.NaN;
            foreach (int i in check)
            {
                float len = PathLength(from, fronts[i], filter, out string status);
                if (status != "PathComplete")
                {
                    len = float.NaN;
                }
                if (i == pick)
                {
                    pickLen = len;
                }
                if (i == straight)
                {
                    straightLen = len;
                }
                if (len < bestLen)
                {
                    bestLen = len;
                    best = i;
                }
            }
            Vector3 b = best >= 0 ? fronts[best] : new Vector3(float.NaN, 0f, float.NaN);
            _obsChoices.WriteLine(string.Format(Inv, "{0:0.00},{1},{2:0.00},{3:0.00},{4},{5:0.00},{6:0.00},{7:0.00},{8:0.00},{9:0.00},{10:0.00},{11:0.00},{12:0.00},{13:0.00},{14:0.00},{15:0.00},{16}",
                ObsTime, w.Id, from.x, from.z, fronts.Count, fronts[pick].x, fronts[pick].z, pickLen, b.x, b.z, bestLen,
                fronts[straight].x, fronts[straight].z, straightLen, grid[pick], best >= 0 ? grid[best] : float.NaN, w.Kind == "buffet" ? 1 : 0));
        }

        private static void ObsStuckPrefix(CustomerView __instance, out (Vector3 pos, bool enabled, string status) __state)
        {
            NavMeshAgent a = ObsAgent(__instance);
            bool on = a != null && a.enabled && a.isOnNavMesh;
            __state = (__instance.transform.position, a != null && a.enabled, on ? a.pathStatus.ToString() : "-");
        }

        private static void ObsStuckPostfix(CustomerView __instance, (Vector3 pos, bool enabled, string status) __state)
        {
            if (_obsEvents == null)
            {
                return;
            }
            NavMeshAgent a = ObsAgent(__instance);
            Vector3 now = __instance.transform.position;
            Vector3 target = ObsData(__instance).MoveTarget;
            string kind = (now - __state.pos).sqrMagnitude > 0.75f * 0.75f ? "warp"
                : __state.enabled && a != null && !a.enabled ? "repath" : null;
            if (kind == null)
            {
                return;
            }
            if (kind == "warp")
            {
                _obsWarps++;
            }
            else
            {
                _obsRepaths++;
            }
            if (_walksByView.TryGetValue(__instance.GetInstanceID(), out Walk w))
            {
                w.Warps += kind == "warp" ? 1 : 0;
                w.Repaths += kind == "repath" ? 1 : 0;
            }
            _obsEvents.WriteLine(string.Format(Inv, "{0:0.0},{1},{2},{3:0.00},{4:0.00},{5:0.00},{6:0.00},{7:0.00},{8:0.00},{9}",
                ObsTime, kind, __instance.GetInstanceID(), __state.pos.x, __state.pos.z, now.x, now.z, target.x, target.z, __state.status));
        }

        private static void ObsSetPositionPrefix(CustomerView __instance, UpdateViewPositionData pos)
        {
            if (_obsEvents == null || __instance == null)
            {
                return;
            }
            Vector3 from = __instance.transform.localPosition;
            Vector3 d = from - pos.Position;
            float cheb = Mathf.Max(Mathf.Abs(d.x), Mathf.Abs(d.z));
            if (!pos.Force && cheb <= 0.5f)
            {
                return;
            }
            _obsSnaps++;
            Vector3 target = ObsData(__instance).MoveTarget;
            _obsEvents.WriteLine(string.Format(Inv, "{0:0.0},snap,{1},{2:0.00},{3:0.00},{4:0.00},{5:0.00},{6:0.00},{7:0.00},{8}",
                ObsTime, __instance.GetInstanceID(), from.x, from.z, pos.Position.x, pos.Position.z, target.x, target.z, pos.Force ? "forced" : $"{cheb:0.0}"));
        }
    }
}
#endif
