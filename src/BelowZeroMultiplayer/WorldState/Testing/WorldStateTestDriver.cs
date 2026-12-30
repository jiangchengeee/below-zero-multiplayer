#if BZM_E2E
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using BelowZeroMultiplayer.WorldSync.Core;
using UnityEngine;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Opt-in end-to-end driver. Environment variables make two normal game
    /// instances create/join a room and run one container scenario without UI
    /// clicks. It is never created unless BZM_E2E_ROLE is set.
    /// </summary>
    internal sealed class WorldStateTestDriver
    {
        private enum Phase
        {
            Connect,
            WorldCreate,
            WorldJoin,
            WorldOpen,
            Room,
            World,
            Settle,
            Spatial,
            Action,
            AfterAction,
            Done
        }

        private readonly Plugin _plugin;
        private readonly LobbyUI _ui;
        private readonly ContainerReplication _containers;
        private readonly EnergyReplication _energy;
        private readonly WorldRuntimeReplication _runtime;
        private readonly string _role;
        private readonly string _directory;
        private readonly string _scenario;
        private readonly string _action;
        private readonly string _actionActor;
        private readonly string _roomName;
        private readonly string _saveSlot;
        private readonly double _settleSeconds;
        private readonly double _afterActionSeconds;
        private readonly double _timeoutSeconds;
        private readonly double _startedAt;
        private readonly bool _singleClient;

        private Phase _phase = Phase.Connect;
        private double _phaseAt;
        private bool _createSent;
        private bool _joinSent;
        private bool _openSent;
        private string _worldID = "";
        private double _conflictActionAt;
        private int _leaseHoldExpected;
        private double _leaseHoldStartedAt;
        private string _actionResult = "";
        private string _error = "";
        private bool _reported;
        private readonly List<SpatialTarget> _spatialTargets = new List<SpatialTarget>();
        private readonly List<string> _spatialChecks = new List<string>();
        private int _spatialStage;
        private double _spatialStageAt;
        private int _spatialVisitIndex;
        private int _spatialMutationBaseline;
        private int _spatialIsolationMessages = -1;
        private bool _spatialCrossRegionChecked;
        private string _attackUid = "";
        private string _attackOwnerRole = "";
        private string _attackPrepare = "";
        private string _attackBefore = "";
        private double _attackWaitingSince;
        private string _missingTargetUid = "";
        private int _missingTargetStage;
        private double _missingTargetStageAt;
        private double _waitDiagAt;
        private int _seaTruckCycleStage;
        private double _seaTruckDetachedAt;
        private string _machinePlanUid = "";
        private int _machinePlanRecipe;
        private float _machinePlanDuration;
        private int _machineActionStage;
        private int _machineCraftStage;
        private int _machineCompleteStage;
        private double _machineCompleteAt;
        private int _machineRuntimeStage;
        private double _machineRuntimeStageAt;
        private string _machineRuntimeBefore = "";
        private string _machineRuntimeAfter = "";
        private int _resyncStormStage;
        private double _resyncCompletedAt;
        private int _resyncRequestedBase;
        private int _resyncSentBase;
        private int _resyncCompletedBase;
        private int _resyncSuppressedBase;
        private int _passengerStage;
        private double _passengerStageAt;
        private string _passengerDetach = "";
        private string _passengerAttach = "";
        private string _passengerBefore = "";
        private string _passengerSplit = "";
        private string _passengerAfter = "";
        private int _vehicleEntryStage;
        private string _vehicleEntryUid = "";
        private double _vehicleEntryAt;
        private double _vehicleEntryDrivingAt;
        private int _vehicleEntryDenialsBefore;
        private Dictionary<string, UnityEngine.Vector3>
            _vehicleIdleStart;
        private float _vehicleIdleDrift;
        private string _vehicleDriftUid = "";
        private int _vehiclePhysicsStage;
        private string _vehiclePhysicsUid = "";
        private float _vehiclePhysicsStartY;
        private double _vehiclePhysicsAt;
        private int _conditionalBaseStage;
        private double _conditionalBaseStageAt;
        private Base _conditionalBase;
        private SeaTruckSegment _conditionalTruck;
        private string _conditionalBaseUid = "";
        private string _conditionalBayUid = "";
        private string _conditionalTruckUid = "";
        private string _conditionalDock = "";
        private int _controlRoomStage;
        private double _controlRoomStageAt;
        private string _controlRoomBaseUid = "";
        private string _controlRoomCell = "";

        private sealed class SpatialTarget
        {
            public int Index;
            public string Role, Uid;
            public UnityEngine.Vector3 Position;
        }

        private WorldStateTestDriver(Plugin plugin, LobbyUI ui,
            ContainerReplication containers, EnergyReplication energy,
            WorldRuntimeReplication runtime, string role)
        {
            _plugin = plugin;
            _ui = ui;
            _containers = containers;
            _energy = energy;
            _runtime = runtime;
            _role = role.ToLowerInvariant();
            _directory = Env("BZM_E2E_DIR", "");
            _scenario = Env("BZM_E2E_SCENARIO", "snapshot").ToLowerInvariant();
            _action = Env("BZM_E2E_ACTION", "none").ToLowerInvariant();
            _actionActor = Env("BZM_E2E_ACTOR", "guest").ToLowerInvariant();
            _roomName = Env("BZM_E2E_ROOM_NAME", "BZM E2E");
            _saveSlot = Env("BZM_E2E_SLOT", "");
            _settleSeconds = EnvDouble("BZM_E2E_SETTLE", 4.0);
            _afterActionSeconds = EnvDouble("BZM_E2E_AFTER_ACTION", 3.0);
            _timeoutSeconds = EnvDouble("BZM_E2E_TIMEOUT", 900.0);
            _singleClient = Env("BZM_E2E_SINGLE", "") == "1";
            _startedAt = Plugin.Clock.Elapsed.TotalSeconds;
            _phaseAt = _startedAt;
        }

        public static WorldStateTestDriver Create(Plugin plugin, LobbyUI ui,
            ContainerReplication containers, EnergyReplication energy,
            WorldRuntimeReplication runtime)
        {
            string role = Env("BZM_E2E_ROLE", "");
            if (string.IsNullOrEmpty(role)) return null;
            if (string.IsNullOrEmpty(Env("BZM_E2E_DIR", "")))
            {
                Plugin.Log.LogWarning("BZM-E2E 已设置 ROLE 但没有 BZM_E2E_DIR，测试驱动不启动");
                return null;
            }
            WorldStateTestDriver driver = new WorldStateTestDriver(
                plugin, ui, containers, energy, runtime, role);
            driver.PrepareDirectory();
            Plugin.Log.LogInfo("BZM-E2E 启动 role=" + driver._role
                + " scenario=" + driver._scenario + " dir=" + driver._directory);
            return driver;
        }

        public void Tick()
        {
            if (_phase == Phase.Done)
            {
                if (!_reported) Report();
                return;
            }

            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (now - _startedAt > _timeoutSeconds)
            {
                Fail("总体超时 " + _timeoutSeconds.ToString("F0", CultureInfo.InvariantCulture)
                    + " 秒，phase=" + _phase);
                return;
            }

            switch (_phase)
            {
                case Phase.Connect:
                    TickConnect();
                    break;
                case Phase.WorldCreate:
                    TickWorldCreate();
                    break;
                case Phase.WorldJoin:
                    TickWorldJoin();
                    break;
                case Phase.WorldOpen:
                    TickWorldOpen();
                    break;
                case Phase.Room:
                    TickRoom();
                    break;
                case Phase.World:
                    TickWorld();
                    break;
                case Phase.Settle:
                    if (now - _phaseAt >= _settleSeconds)
                        Advance(_scenario == "persistent-spatial"
                            ? Phase.Spatial : Phase.Action);
                    break;
                case Phase.Spatial:
                    TickSpatial(now);
                    break;
                case Phase.Action:
                    TickAction();
                    break;
                case Phase.AfterAction:
                    if (InterruptedHandoff && ((_role == "guest" && !_plugin.IsWorldCoordinator)
                        || (_role == "member2" && !File.Exists(Path.Combine(_directory, "handoff-seconds.txt")))))
                    {
                        _phaseAt = now;
                        return;
                    }
                    double afterAction = _afterActionSeconds;
                    if (_scenario == "persistent-machine-takeover"
                        && _role == "guest")
                        afterAction = Math.Min(afterAction, 3.0);
                    if (now - _phaseAt >= afterAction)
                    {
                        if (_role != "host" && HandoffLoot)
                        {
                            try { _plugin.CheckHandoffPickupForTest(_directory, _role); }
                            catch (Exception e) { Fail("pickup result " + e); return; }
                        }
                        if (_vehicleIdleStart != null)
                            _vehicleIdleDrift = CaptureVehicleDrift(
                                _vehicleIdleStart);
                        Advance(Phase.Done);
                    }
                    break;
            }
        }

        private void TickConnect()
        {
            if (_plugin.NetworkPlayerId == 0) return;
            if (_scenario == "identity")
            {
                // Identity acceptance only needs the real plugin to finish
                // provider selection, persist/load its file and complete the
                // server HELLO/WELCOME exchange. No story scene is required.
                Advance(Phase.Done);
                return;
            }

            // Awake 比主菜单早得多。等 uGUI_MainMenu.main 真正创建后再建房，
            // 否则 ROOM_CREATED 会立即调用 SaveLoader.Load，但此时没有菜单可加载。
            if (!_plugin.IsMainMenuReadyForTest) return;
            if (IsPersistentScenario)
            {
                if (_role == "host") Advance(Phase.WorldCreate);
                else if (_role == "guest") Advance(Phase.WorldJoin);
                else if (_role == "member2") Advance(Phase.WorldJoin);
                else if (_role == "member3") Advance(Phase.WorldJoin);
                else if (_role == "reopen") Advance(Phase.WorldOpen);
                else Fail("未知 BZM_E2E_ROLE: " + _role);
                return;
            }
            Advance(Phase.Room);
        }

        private void TickWorldCreate()
        {
            if (!_createSent)
            {
                _createSent = _scenario == "persistent-newgame"
                    ? _ui.CreateNewGameWorldForTest(_roomName, 4)
                    : _ui.CreateWorldForTest(_roomName, 4, _saveSlot);
                if (!_createSent) Fail("无法发送 WORLD_CREATE");
                return;
            }
            string worldID = _ui.LastCreatedWorldID;
            if (string.IsNullOrEmpty(worldID) || !_ui.IsWorldPreparedForTest) return;
            _worldID = worldID;
            if (_scenario == "persistent-newgame")
            {
                // LobbyUI adopts the current new game and sends WORLD_OPEN
                // itself as soon as its first save finishes uploading.
                _openSent = true;
            }
            else
            {
                _openSent = _ui.OpenWorldForTest(worldID);
                if (!_openSent)
                {
                    Fail("无法发送 WORLD_OPEN");
                    return;
                }
            }
            // Publish after sending OPEN so the guest validates that the
            // creator has already become the initial runtime coordinator.
            WriteAtomic(Path.Combine(_directory, "world.txt"), worldID);
            Advance(Phase.WorldOpen);
        }

        private void TickWorldJoin()
        {
            if (!_openSent)
            {
                string worldID = ReadTextIfExists(Path.Combine(_directory, "world.txt")).Trim();
                if (string.IsNullOrEmpty(worldID)) return;
                _worldID = worldID;
                _openSent = _ui.JoinWorldForTest(worldID);
                if (!_openSent)
                {
                    Fail("无法发送 WORLD_JOIN");
                    return;
                }
                Advance(Phase.WorldOpen);
            }
        }

        private bool _lateLoadSignalled;

        private void TickWorldOpen()
        {
            if (string.IsNullOrEmpty(_worldID))
                _worldID = ReadTextIfExists(Path.Combine(_directory, "world.txt")).Trim();
            if (!_openSent && !string.IsNullOrEmpty(_worldID))
                _openSent = _ui.OpenWorldForTest(_worldID);
            if (_scenario == "persistent-seatruck-ride" && _role == "guest"
                && _plugin.IsWorldRestoreReady && !_plugin.IsWorldGameplayReady)
                _plugin.InjectStaleCabinForTest(_directory);
            if (_scenario == "persistent-seatruck-ride" && _role == "guest"
                && _plugin.IsPersistentWorldSession && !_lateLoadSignalled)
            {
                WriteAtomic(Path.Combine(_directory, "guest-loading.txt"), "1");
                _lateLoadSignalled = true;
            }
            if (!_plugin.IsWorldReadyForTest)
            {
                WriteWaitDiag();
                return;
            }
            OnWorldReady();
        }

        private void WriteWaitDiag()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (now < _waitDiagAt) return;
            _waitDiagAt = now + 5.0;
            WriteAtomic(Path.Combine(_directory, "wait-" + _role + ".txt"),
                _plugin.WorldReadinessForTest);
        }

        private void OnWorldReady()
        {
            WriteAtomic(Path.Combine(_directory, "ready-" + _role + ".txt"), "1");
            if (_scenario == "persistent-seatruck-ride" && _role != "reopen")
            {
                try { if (!_plugin.TickLateJoinForTest(_directory, _role)) return; }
                catch (Exception e) { Fail("late join: " + e); return; }
            }
            if (_scenario == "persistent-p1" || _scenario == "persistent-spatial")
            {
                // Four-player stress compares one common materialized point.
                // Do not let early loaders finish settle/action reports while
                // slower peers are still restoring their base save.
                if (!File.Exists(Path.Combine(_directory, "ready-host.txt"))
                    || !File.Exists(Path.Combine(_directory, "ready-guest.txt"))
                    || !File.Exists(Path.Combine(_directory, "ready-member2.txt"))
                    || !File.Exists(Path.Combine(_directory, "ready-member3.txt")))
                    return;
            }
            if (HandoffLoot && _role != "reopen" && File.Exists(Path.Combine(_directory, "third-picker"))
                && !File.Exists(Path.Combine(_directory, "ready-member2.txt"))) return;
            if (!_singleClient && _role != "reopen"
                && (!File.Exists(Path.Combine(_directory, "ready-host.txt"))
                    || !File.Exists(Path.Combine(_directory, "ready-guest.txt")))) return;
            Advance(Phase.Settle);
        }

        private void TickRoom()
        {
            if (_role == "host")
            {
                if (!_createSent)
                {
                    _createSent = _ui.CreateRoomForTest(_roomName, _saveSlot);
                    if (!_createSent) Fail("无法发送 ROOM_CREATE");
                    return;
                }
                if (!_ui.InRoom) return;

                WriteAtomic(Path.Combine(_directory, "room.txt"), _ui.RoomId);
                Advance(Phase.World);
                return;
            }

            if (_role != "guest")
            {
                Fail("未知 BZM_E2E_ROLE: " + _role);
                return;
            }
            if (!_joinSent)
            {
                string roomId = ReadTextIfExists(Path.Combine(_directory, "room.txt"));
                if (string.IsNullOrEmpty(roomId)) return;
                _joinSent = _ui.JoinRoomForTest(roomId.Trim());
                if (!_joinSent) Fail("无法发送 ROOM_JOIN");
                return;
            }
            if (_ui.InRoom) Advance(Phase.World);
        }

        private void TickWorld()
        {
            if (!_plugin.IsWorldReadyForTest)
            {
                WriteWaitDiag();
                return;
            }
            if (IsPersistentScenario) OnWorldReady();
            else
            {
                WriteAtomic(Path.Combine(_directory, "ready-" + _role + ".txt"), "1");
                if (!File.Exists(Path.Combine(_directory, "ready-host.txt"))
                    || !File.Exists(Path.Combine(_directory, "ready-guest.txt"))) return;
                Advance(Phase.Settle);
            }
        }

        private static readonly string[] SpatialRoles =
        {
            "host", "guest", "member2", "member3",
        };

        private int SpatialRoleIndex
        {
            get
            {
                for (int i = 0; i < SpatialRoles.Length; i++)
                    if (SpatialRoles[i] == _role) return i;
                return -1;
            }
        }

        private string SpatialPlanPath
        {
            get { return Path.Combine(_directory, "spatial-plan.tsv"); }
        }

        private string SpatialActionPath(string role)
        {
            return Path.Combine(_directory, "spatial-action-" + role + ".txt");
        }

        private void TickSpatial(double now)
        {
            if (_spatialStage == 0)
            {
                _plugin.DisableWorldSnapshotsForTest();
                if (_role == "reopen")
                {
                    if (!File.Exists(SpatialPlanPath)) return;
                    if (!ReadSpatialPlan()) return;
                    _spatialVisitIndex = 0;
                    if (!TeleportToSpatialTarget(_spatialVisitIndex)) return;
                    _spatialStage = 20;
                    _spatialStageAt = now;
                    return;
                }
                if (_role == "host" && !File.Exists(SpatialPlanPath))
                {
                    if (!BuildAndWriteSpatialPlan()) return;
                }
                if (!File.Exists(SpatialPlanPath)) return;
                if (!ReadSpatialPlan()) return;
                if (!TeleportToSpatialTarget(SpatialRoleIndex)) return;
                _spatialStage = 1;
                _spatialStageAt = now;
                return;
            }

            if (_spatialStage == 1)
            {
                if (now - _spatialStageAt < 15.0) return;
                float snapshotAt = _containers.LastSnapshotActivityForTest;
                if (snapshotAt >= 0f && now - snapshotAt < 10.0)
                    return;
                _spatialMutationBaseline = _containers.ReceivedMutationCountForTest;
                _actionResult = _containers.MoveNearestAvailableItemForTest(35f);
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("目标区域 35m 内没有两个可移动物品的共享容器");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 分散区域移动: " + _actionResult);
                _spatialStage = 2;
                _spatialStageAt = now;
                return;
            }

            if (_spatialStage == 2)
            {
                if (now - _spatialStageAt < 10.0) return;
                _spatialIsolationMessages =
                    _containers.ReceivedMutationCountForTest - _spatialMutationBaseline;
                WriteAtomic(SpatialActionPath(_role), _actionResult);
                _spatialStage = 3;
                return;
            }

            if (_spatialStage == 3)
            {
                for (int i = 0; i < SpatialRoles.Length; i++)
                    if (!File.Exists(SpatialActionPath(SpatialRoles[i]))) return;
                int next = (SpatialRoleIndex + 1) % SpatialRoles.Length;
                if (!TeleportToSpatialTarget(next)) return;
                _spatialVisitIndex = next;
                _spatialStage = 4;
                _spatialStageAt = now;
                return;
            }

            if (_spatialStage == 4)
            {
                if (now - _spatialStageAt < 15.0) return;
                string nextRole = SpatialRoles[_spatialVisitIndex];
                _spatialCrossRegionChecked = VerifyActionInCurrentContainers(nextRole);
                if (!_spatialCrossRegionChecked)
                {
                    Fail("进入 " + nextRole + " 区域后未恢复对方 mutation");
                    return;
                }
                _spatialChecks.Add("entered " + nextRole
                    + " region and received materialized item");
                Advance(Phase.AfterAction);
                return;
            }

            if (_spatialStage == 20)
            {
                if (now - _spatialStageAt < 15.0) return;
                string targetRole = SpatialRoles[_spatialVisitIndex];
                bool ok = VerifyActionInCurrentContainers(targetRole);
                if (!ok)
                {
                    Fail("重启后进入 " + targetRole + " 区域未恢复 mutation");
                    return;
                }
                _spatialChecks.Add("reopen restored " + targetRole + " region");
                _spatialVisitIndex++;
                if (_spatialVisitIndex >= SpatialRoles.Length)
                {
                    _spatialCrossRegionChecked = true;
                    Advance(Phase.AfterAction);
                    return;
                }
                if (!TeleportToSpatialTarget(_spatialVisitIndex)) return;
                _spatialStageAt = now;
            }
        }

        private bool BuildAndWriteSpatialPlan()
        {
            List<WorldEntityPosition> positions = _containers.CaptureEntityPositionsForTest();
            List<WorldEntityPosition> candidates = new List<WorldEntityPosition>();
            for (int i = 0; i < positions.Count; i++)
            {
                WorldEntityPosition candidate = positions[i];
                if (candidate == null || string.IsNullOrEmpty(candidate.Uid)
                    || !IsFinite(candidate.Position)) continue;
                bool hasNeighbor = false;
                for (int j = 0; j < positions.Count; j++)
                {
                    WorldEntityPosition other = positions[j];
                    if (other == null || other == candidate) continue;
                    if ((other.Position - candidate.Position).sqrMagnitude <= 35f * 35f)
                    {
                        hasNeighbor = true;
                        break;
                    }
                }
                if (hasNeighbor) candidates.Add(candidate);
            }
            if (candidates.Count < 4)
            {
                Fail("成熟存档不足四个可操作容器聚簇，candidates=" + candidates.Count);
                return false;
            }

            UnityEngine.Vector3 center = UnityEngine.Vector3.zero;
            for (int i = 0; i < candidates.Count; i++) center += candidates[i].Position;
            center /= candidates.Count;
            List<WorldEntityPosition> selected = new List<WorldEntityPosition>();
            WorldEntityPosition first = candidates[0];
            float bestFromCenter = -1f;
            for (int i = 0; i < candidates.Count; i++)
            {
                float distance = (candidates[i].Position - center).sqrMagnitude;
                if (distance > bestFromCenter)
                {
                    bestFromCenter = distance;
                    first = candidates[i];
                }
            }
            selected.Add(first);
            while (selected.Count < 4)
            {
                WorldEntityPosition choice = null;
                float bestMinimum = -1f;
                for (int i = 0; i < candidates.Count; i++)
                {
                    WorldEntityPosition candidate = candidates[i];
                    if (selected.Contains(candidate)) continue;
                    float minimum = float.MaxValue;
                    for (int s = 0; s < selected.Count; s++)
                    {
                        float distance = UnityEngine.Vector3.Distance(
                            candidate.Position, selected[s].Position);
                        if (distance < minimum) minimum = distance;
                    }
                    if (minimum > bestMinimum)
                    {
                        bestMinimum = minimum;
                        choice = candidate;
                    }
                }
                if (choice == null || bestMinimum < 40f)
                {
                    Fail("成熟存档不足四个相距 40m 以上的容器聚簇，best="
                        + bestMinimum.ToString("F1", CultureInfo.InvariantCulture));
                    return false;
                }
                selected.Add(choice);
            }

            StringBuilder plan = new StringBuilder();
            plan.Append("1\n");
            for (int i = 0; i < selected.Count; i++)
            {
                WorldEntityPosition target = selected[i];
                plan.Append(i).Append('\t').Append(SpatialRoles[i]).Append('\t')
                    .Append(target.Uid).Append('\t')
                    .Append(target.Position.x.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(target.Position.y.ToString("R", CultureInfo.InvariantCulture)).Append('\t')
                    .Append(target.Position.z.ToString("R", CultureInfo.InvariantCulture)).Append('\n');
            }
            WriteAtomic(SpatialPlanPath, plan.ToString());
            Plugin.Log.LogInfo("BZM-E2E 已生成四区域计划: " + SpatialPlanPath);
            return true;
        }

        private bool ReadSpatialPlan()
        {
            if (_spatialTargets.Count == 4) return true;
            try
            {
                string[] lines = File.ReadAllLines(SpatialPlanPath);
                if (lines.Length < 5 || lines[0] != "1") return false;
                for (int i = 1; i < 5; i++)
                {
                    string[] parts = lines[i].Split('\t');
                    if (parts.Length != 6) return false;
                    float x, y, z;
                    if (!float.TryParse(parts[3], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out x)
                        || !float.TryParse(parts[4], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out y)
                        || !float.TryParse(parts[5], NumberStyles.Float,
                            CultureInfo.InvariantCulture, out z)) return false;
                    _spatialTargets.Add(new SpatialTarget
                    {
                        Index = int.Parse(parts[0], CultureInfo.InvariantCulture),
                        Role = parts[1], Uid = parts[2],
                        Position = new UnityEngine.Vector3(x, y, z),
                    });
                }
                _spatialTargets.Sort(delegate(SpatialTarget a, SpatialTarget b)
                {
                    return a.Index.CompareTo(b.Index);
                });
                return _spatialTargets.Count == 4;
            }
            catch (Exception e)
            {
                Plugin.Log.LogWarning("BZM-E2E 读取区域计划失败: " + e.Message);
                return false;
            }
        }

        private bool TeleportToSpatialTarget(int index)
        {
            if (index < 0 || index >= _spatialTargets.Count)
            {
                Fail("无效的分散区域索引 " + index);
                return false;
            }
            SpatialTarget target = _spatialTargets[index];
            bool ok = _plugin.TeleportLocalPlayerForTest(
                target.Position + new UnityEngine.Vector3(0f, 2f, 0f));
            if (!ok) Fail("游戏尚未允许传送到分散区域");
            return ok;
        }

        private bool VerifyActionInCurrentContainers(string role)
        {
            string raw = ReadTextIfExists(SpatialActionPath(role)).Trim();
            string[] action = raw.Split(',');
            if (action.Length < 3) return false;
            string itemUid = action[0], destinationUid = action[2];
            List<SyncContainerSnapshot> loaded = _containers.CaptureDebugState();
            for (int i = 0; i < loaded.Count; i++)
            {
                if (loaded[i].ContainerUid != destinationUid) continue;
                for (int j = 0; j < loaded[i].Items.Count; j++)
                    if (loaded[i].Items[j].ItemUid == itemUid) return true;
            }
            return false;
        }

        private static bool IsFinite(UnityEngine.Vector3 value)
        {
            return !float.IsNaN(value.x) && !float.IsInfinity(value.x)
                && !float.IsNaN(value.y) && !float.IsInfinity(value.y)
                && !float.IsNaN(value.z) && !float.IsInfinity(value.z);
        }

        private bool HandoffLoot => _scenario == "persistent-handoff"
            && File.Exists(Path.Combine(_directory, "handoff-loot"));

        private bool InterruptedHandoff => _scenario == "persistent-handoff"
            && File.Exists(Path.Combine(_directory, "interrupt-snapshot"));

        private void TickAction()
        {
            if (_scenario == "persistent-idle-physics" && _role == "guest"
                && !File.Exists(Path.Combine(_directory, "result-host.json"))) return;
            if (_scenario == "persistent-machines" && _role != "reopen"
                && File.Exists(Path.Combine(_directory, "machine-animation")))
            {
                try { if (!_plugin.TickMachineAnimationForTest(_directory, _role)) return; }
                catch (Exception e) { Fail("machine animation " + e); return; }
            }
            if (_scenario == "persistent-machine-conflict" && _role == "host")
            {
                MachineActionDiag(10, "ready for guest craft");
                string ready = Path.Combine(
                    _directory, "machine-conflict-ready.txt");
                if (!File.Exists(ready)) WriteAtomic(ready, "1");
            }
            if (_action == "machineconflict"
                || _action == "machinetakeover")
                MachineActionDiag(1, "entered action=" + _action
                    + " actor=" + _actionActor);
            if (_scenario == "persistent-conflict" && _role == "guest"
                && _action == "move")
            {
                string actionReady = Path.Combine(_directory, "conflict-action-ready.txt");
                if (!File.Exists(actionReady)) WriteAtomic(actionReady, "1");
                if (!File.Exists(Path.Combine(_directory, "conflict-hold.txt")))
                    return;
                if (_conflictActionAt == 0.0)
                    _conflictActionAt = Plugin.Clock.Elapsed.TotalSeconds + 1.5;
                if (Plugin.Clock.Elapsed.TotalSeconds < _conflictActionAt)
                    return;
            }
            if (_scenario == "persistent-handoff" && _role != "reopen")
            {
                if (HandoffLoot)
                {
                    try { if (!_plugin.AttemptHandoffPickupForTest(_directory, _role)) return; }
                    catch (Exception e) { Fail("pickup attempt " + e); return; }
                }
                if (InterruptedHandoff && _role == "host")
                {
                    _plugin.DisableWorldSnapshotsForTest();
                    _plugin.SendWorldState("CONT_SYNC_BEGIN", "handoff-box");
                    _plugin.SendWorldState("ENERGY_SYNC_BEGIN", "handoff-cell");
                    Advance(Phase.AfterAction);
                    return;
                }
                if (_role == "guest")
                {
                    if (InterruptedHandoff)
                    {
                        if (!File.Exists(Path.Combine(_directory, "barriers-ready"))) return;
                        string cell = _energy.ChangeBatteryForTest();
                        if (cell == "") { Fail("no loaded cell for handoff"); return; }
                        WriteAtomic(Path.Combine(_directory, "handoff-cell.txt"), cell);
                    }
                    else if (!_plugin.IsWorldCoordinator) return;
                }
            }
            if (_action == "none"
                || (_actionActor != _role
                    && !((_action == "attack"
                            || _action == "creaturemissingtarget")
                        && _actionActor == "both")))
            {
                if (_scenario == "persistent-world")
                    _vehicleIdleStart = CaptureVehiclePositions();
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "attack")
            {
                TickCreatureAttack();
                return;
            }
            if (_action == "creaturemissingtarget")
            {
                TickCreatureMissingTarget();
                return;
            }
            if (_action == "machineobserve")
            {
                _actionResult =
                    "before_state=" + _plugin.CapturePlayerStateForTest();
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "leasehold")
            {
                if (!File.Exists(Path.Combine(_directory, "conflict-action-ready.txt")))
                    return;
                if (_leaseHoldExpected == 0)
                {
                    _leaseHoldExpected = _plugin.HoldContainerLeasesForTest(3000);
                    _leaseHoldStartedAt = Plugin.Clock.Elapsed.TotalSeconds;
                    if (_leaseHoldExpected <= 0)
                        Fail("没有可持有租约的已加载共享容器");
                    return;
                }
                if (_plugin.HeldLeaseCountForTest < _leaseHoldExpected)
                {
                    if (Plugin.Clock.Elapsed.TotalSeconds - _leaseHoldStartedAt > 5.0)
                        Fail("等待容器租约 GRANTED 超时");
                    return;
                }
                _actionResult = "held=" + _leaseHoldExpected;
                WriteAtomic(Path.Combine(_directory, "conflict-hold.txt"), _actionResult);
                Plugin.Log.LogInfo("BZM-E2E 已持有容器租约 " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "move")
            {
                _actionResult = _containers.MoveFirstAvailableItemForTest();
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("真实世界里没有找到两个可移动物品的共享容器");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已移动物品: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "battery")
            {
                _actionResult = _energy.DebugAdjustCharge(-0.25f);
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("真实世界里没有找到带电池的共享 EnergyMixin");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已调整电池电量: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "oxygen")
            {
                _actionResult = _plugin.SetOxygenForTest(0.4f);
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("无法写入测试氧气值");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已调整氧气: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "seatruckdetach")
            {
                _actionResult = _plugin.DetachSeaTruckTailForTest();
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("没有找到可拆分的海蛟号车厢链");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已拆分海蛟号: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "seatruckcycle")
            {
                if (_seaTruckCycleStage == 0)
                {
                    string detached = _plugin.DetachSeaTruckTailForTest();
                    if (string.IsNullOrEmpty(detached))
                    {
                        Fail("没有找到可拆分的海蛟号车厢链");
                        return;
                    }
                    _actionResult = "detach=" + detached;
                    _seaTruckDetachedAt = Plugin.Clock.Elapsed.TotalSeconds;
                    _seaTruckCycleStage = 1;
                    Plugin.Log.LogInfo("BZM-E2E 已拆分海蛟号: " + detached);
                    return;
                }
                if (_seaTruckCycleStage == 1)
                {
                    if (_plugin.SeaTruckTopologyGroupCountForTest < 2)
                    {
                        if (Plugin.Clock.Elapsed.TotalSeconds
                            - _seaTruckDetachedAt > 8.0)
                            Fail("等待拆分拓扑成为权威状态超时");
                        return;
                    }
                    string attached = _plugin.ReattachSeaTruckTailForTest();
                    if (string.IsNullOrEmpty(attached))
                    {
                        Fail("海蛟号拆分后无法重新拼接");
                        return;
                    }
                    _actionResult += "|attach=" + attached;
                    _seaTruckCycleStage = 2;
                    Plugin.Log.LogInfo("BZM-E2E 已重新拼接海蛟号: " + attached);
                    Advance(Phase.AfterAction);
                    return;
                }
            }
            if (_action == "seatruckfault")
            {
                _plugin.InjectSeaTruckApplyFailureForTest();
                _actionResult = _plugin.DetachSeaTruckTailForTest();
                if (string.IsNullOrEmpty(_actionResult))
                {
                    Fail("没有找到可注入拓扑失败的海蛟号车厢链");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已注入海蛟号应用失败: "
                    + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "truckride")
            {
                try
                {
                    if (_plugin.TickRideForTest(_directory, _role))
                    {
                        _actionResult = "rode-and-drove";
                        Advance(Phase.AfterAction);
                    }
                }
                catch (Exception e) { Fail("ride: " + e); }
                return;
            }
            if (_action == "seatruckpassengercycle")
            {
                double now = Plugin.Clock.Elapsed.TotalSeconds;
                if (_passengerStage == 0)
                {
                    if (string.IsNullOrEmpty(_plugin.EnterSeaTruckForTest()))
                    {
                        Fail("没有找到可进入的 SeaTruck 主舱");
                        return;
                    }
                    _passengerBefore =
                        _plugin.CaptureSeaTruckPassengerForTest();
                    _passengerDetach = _plugin.DetachSeaTruckTailForTest();
                    if (string.IsNullOrEmpty(_passengerDetach))
                    {
                        Fail("乘客状态下无法拆分 SeaTruck");
                        return;
                    }
                    _passengerStage = 1;
                    return;
                }
                if (_passengerStage == 1)
                {
                    if (_plugin.SeaTruckTopologyGroupCountForTest < 2) return;
                    _passengerStage = 2;
                    _passengerStageAt = now;
                    return;
                }
                if (_passengerStage == 2)
                {
                    if (now - _passengerStageAt < 0.5) return;
                    _passengerSplit =
                        _plugin.CaptureSeaTruckPassengerForTest();
                    _passengerAttach = _plugin.ReattachSeaTruckTailForTest();
                    if (string.IsNullOrEmpty(_passengerAttach))
                    {
                        Fail("乘客状态下无法重新拼接 SeaTruck");
                        return;
                    }
                    _passengerStage = 3;
                    _passengerStageAt = now;
                    return;
                }
                if (now - _passengerStageAt < 0.5
                    || _plugin.SeaTruckTopologyGroupCountForTest != 1
                    || _plugin.SeaTruckTopologyGenerationForTest < 3)
                    return;
                _passengerAfter =
                    _plugin.CaptureSeaTruckPassengerForTest();
                _plugin.ExitSeaTruckForTest();
                _actionResult = "detach=" + _passengerDetach
                    + "|attach=" + _passengerAttach
                    + "|before=" + _passengerBefore
                    + "|split=" + _passengerSplit
                    + "|after=" + _passengerAfter;
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "vehicleentryhold")
            {
                TickVehicleEntryHold();
                return;
            }
            if (_action == "vehicleentrydeny")
            {
                TickVehicleEntryDeny();
                return;
            }
            if (_action == "vehiclerestingphysics")
            {
                TickVehicleRestingPhysics();
                return;
            }
            if (_action == "baseconditional")
            {
                TickConditionalBase();
                return;
            }
            if (_action == "controlroom")
            {
                TickControlRoom();
                return;
            }
            if (_action == "machinecraft")
            {
                bool coordinated = _scenario == "persistent-machine-conflict"
                    || _scenario == "persistent-machine-takeover";
                if (_scenario == "persistent-machine-conflict"
                    && !File.Exists(Path.Combine(
                        _directory, "machine-conflict-ready.txt")))
                    return;
                if (_machineCraftStage == 0)
                {
                    float duration = coordinated ? 12f : 120f;
                    _actionResult = _plugin.StartFabricatorCraftForTest(
                        duration);
                    if (string.IsNullOrEmpty(_actionResult))
                    {
                        Fail("没有找到可制造且材料满足的基地制造机配方");
                        return;
                    }
                    string[] plan = _actionResult.Split('|');
                    if (coordinated && plan.Length == 3)
                    {
                        _machinePlanUid = plan[0];
                        int.TryParse(plan[1], NumberStyles.Integer,
                            CultureInfo.InvariantCulture,
                            out _machinePlanRecipe);
                        float.TryParse(plan[2], NumberStyles.Float,
                            CultureInfo.InvariantCulture,
                            out _machinePlanDuration);
                        _machineCraftStage = 1;
                        Plugin.Log.LogInfo(
                            "BZM-E2E 已开始制造，等待独占权: "
                            + _actionResult);
                        return;
                    }
                    WriteAtomic(
                        Path.Combine(_directory, "machine-plan.txt"),
                        _actionResult + "\n");
                    Plugin.Log.LogInfo("BZM-E2E 已开始制造: " + _actionResult);
                    Advance(Phase.AfterAction);
                    return;
                }
                string entity = "basemachine:" + _machinePlanUid;
                if (!_plugin.IsLocalSimulationOwnerForTest(entity)) return;
                WriteAtomic(
                    Path.Combine(_directory, "machine-plan.txt"),
                    _actionResult + "\n");
                _machineCraftStage = 2;
                MachineActionDiag(11, "published plan after exclusive grant");
                Plugin.Log.LogInfo("BZM-E2E 制造机独占权已确认: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "machinecomplete")
            {
                if (_machineCompleteStage == 0)
                {
                    string started =
                        _plugin.StartFabricatorCraftWithResourcesForTest(3f);
                    if (string.IsNullOrEmpty(started))
                    {
                        Fail("没有找到材料满足且能启动的原版制造配方");
                        return;
                    }
                    _actionResult = started;
                    _machineCompleteStage = 1;
                    _machineCompleteAt =
                        Plugin.Clock.Elapsed.TotalSeconds;
                    Plugin.Log.LogInfo(
                        "BZM-E2E 已通过原版材料扣除开始制造");
                    return;
                }
                string captured =
                    _plugin.CaptureFabricatorCraftCompletionForTest();
                if (string.IsNullOrEmpty(captured))
                {
                    Fail("无法定位已开始的制造机");
                    return;
                }
                if (captured.StartsWith("waiting|",
                        StringComparison.Ordinal))
                {
                    if (Plugin.Clock.Elapsed.TotalSeconds
                        - _machineCompleteAt > 12.0)
                        Fail("制造机未在期限内完成并拾取产物: " + captured);
                    return;
                }
                if (!captured.StartsWith("complete|",
                        StringComparison.Ordinal))
                {
                    Fail("制造闭环捕获失败: " + captured);
                    return;
                }
                _actionResult = captured;
                Plugin.Log.LogInfo("BZM-E2E 制造闭环完成");
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "machineconflict")
            {
                if (!LoadMachinePlan())
                {
                    MachineActionDiag(2, "waiting machine-plan.txt");
                    return;
                }
                MachineActionDiag(3, "loaded " + _machinePlanUid);
                double now = Plugin.Clock.Elapsed.TotalSeconds;
                if (_conflictActionAt == 0.0)
                {
                    _conflictActionAt = now + 2.0;
                    MachineActionDiag(4, "waiting preemption delay");
                    return;
                }
                if (now < _conflictActionAt) return;
                MachineActionDiag(5, "starting competing craft");
                string started = _plugin.StartFabricatorCraftOnUidForTest(
                    _machinePlanUid, _machinePlanRecipe,
                    _machinePlanDuration);
                if (string.IsNullOrEmpty(started))
                {
                    Fail("无法在同一制造机上发起竞争制作");
                    return;
                }
                _actionResult = "preempt=" + started;
                Plugin.Log.LogInfo("BZM-E2E 已抢占制造机: " + started);
                MachineActionDiag(6, "preempt=" + started);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "machinetakeover")
            {
                if (!LoadMachinePlan())
                {
                    MachineActionDiag(2, "waiting machine-plan.txt");
                    return;
                }
                MachineActionDiag(3, "loaded " + _machinePlanUid);
                string entity = "basemachine:" + _machinePlanUid;
                if (!_plugin.IsLocalSimulationOwnerForTest(entity)) return;
                _actionResult = "takeover=" + _machinePlanUid
                    + "|owner=" + _plugin.NetworkPlayerId.ToString(
                        CultureInfo.InvariantCulture);
                Plugin.Log.LogInfo("BZM-E2E 已接管制造机: " + _actionResult);
                MachineActionDiag(4, "takeover=" + _machinePlanUid);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "machineruntimecycle")
            {
                double now = Plugin.Clock.Elapsed.TotalSeconds;
                if (_machineRuntimeStage == 0)
                {
                    _plugin.ClaimAllMachineSimulationsForTest();
                    _machineRuntimeStage = 1;
                    _machineRuntimeStageAt = now;
                    return;
                }
                if (_machineRuntimeStage == 1)
                {
                    if (now - _machineRuntimeStageAt < 1.5) return;
                    _machineRuntimeBefore =
                        _plugin.CaptureMachineRuntimeForTest();
                    _plugin.ReleaseAndYieldMachineSimulationsForTest(15.0);
                    _machineRuntimeStage = 2;
                    _machineRuntimeStageAt = now;
                    return;
                }
                if (now - _machineRuntimeStageAt < 6.0) return;
                _machineRuntimeAfter =
                    _plugin.CaptureMachineRuntimeForTest();
                _actionResult = "owner-switch;before="
                    + _machineRuntimeBefore + ";after="
                    + _machineRuntimeAfter;
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "machineruntimefollow")
            {
                double now = Plugin.Clock.Elapsed.TotalSeconds;
                if (_machineRuntimeStage == 0)
                {
                    _machineRuntimeStage = 1;
                    _machineRuntimeStageAt = now;
                    return;
                }
                if (now - _machineRuntimeStageAt < 9.5) return;
                _actionResult = "followed";
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "resyncstorm")
            {
                double now = Plugin.Clock.Elapsed.TotalSeconds;
                if (_resyncStormStage == 0)
                {
                    _resyncRequestedBase = _ui.WorldResyncRequestedForTest;
                    _resyncSentBase = _ui.WorldResyncSentForTest;
                    _resyncCompletedBase = _ui.WorldResyncCompletedForTest;
                    _resyncSuppressedBase = _ui.WorldResyncSuppressedForTest;
                    for (int i = 0; i < 100; i++)
                        _ui.RequestWorldResync("injected");
                    _resyncStormStage = 1;
                    return;
                }
                if (_resyncStormStage == 1)
                {
                    if (_ui.WorldResyncCompletedForTest
                        <= _resyncCompletedBase) return;
                    _resyncCompletedAt = now;
                    for (int i = 0; i < 100; i++)
                        _ui.RequestWorldResync("injected");
                    _resyncStormStage = 2;
                    return;
                }
                if (now - _resyncCompletedAt < 2.1) return;
                _actionResult = "requested="
                    + (_ui.WorldResyncRequestedForTest
                        - _resyncRequestedBase) + ";sent="
                    + (_ui.WorldResyncSentForTest - _resyncSentBase)
                    + ";completed="
                    + (_ui.WorldResyncCompletedForTest
                        - _resyncCompletedBase) + ";suppressed="
                    + (_ui.WorldResyncSuppressedForTest
                        - _resyncSuppressedBase);
                Advance(Phase.AfterAction);
                return;
            }
            if (_action == "runtime")
            {
                string time = _runtime.DebugAdvanceTime(30);
                string power = _runtime.DebugPulseBasePower();
                _actionResult = "time=" + time + ";power=" + power;
                if (string.IsNullOrEmpty(time) && string.IsNullOrEmpty(power))
                {
                    Fail("没有找到可调整的昼夜或基地电力");
                    return;
                }
                Plugin.Log.LogInfo("BZM-E2E 已调整运行状态: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }
            Fail("未知 BZM_E2E_ACTION: " + _action);
        }

        private void TickConditionalBase()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_conditionalBaseStage == 0)
            {
                VehicleDockingBay[] bays =
                    Resources.FindObjectsOfTypeAll<VehicleDockingBay>();
                VehicleDockingBay bay = null;
                Base targetBase = null;
                for (int i = 0; i < bays.Length; i++)
                {
                    VehicleDockingBay candidate = bays[i];
                    if (candidate == null
                        || !candidate.gameObject.scene.IsValid()
                        || !candidate.gameObject.activeInHierarchy) continue;
                    // 普通月池只停海蛟号主舱；整列带模块停靠的是
                    // MoonpoolExpansion（Seatruck Dock），不能混用。
                    if (candidate.MoonpoolExpansionEnabled()) continue;
                    Base parent = candidate.GetComponentInParent<Base>();
                    if (parent == null || parent.isGhost) continue;
                    bay = candidate;
                    targetBase = parent;
                    break;
                }
                if (bay == null || targetBase == null)
                {
                    Fail("代表存档中没有可用的月池 VehicleDockingBay");
                    return;
                }

                SeaTruckSegment truck = null;
                Dockable dockable = null;
                SeaTruckSegment[] trucks =
                    Resources.FindObjectsOfTypeAll<SeaTruckSegment>();
                for (int i = 0; i < trucks.Length; i++)
                {
                    SeaTruckSegment candidate = trucks[i];
                    if (candidate == null
                        || !candidate.gameObject.scene.IsValid()
                        || !candidate.gameObject.activeInHierarchy) continue;
                    Dockable candidateDock =
                        candidate.GetComponentInParent<Dockable>();
                    if (candidateDock == null || candidateDock.isDocked) continue;
                    if (truck == null || candidate.isMainCab)
                    {
                        truck = candidate;
                        dockable = candidateDock;
                        if (candidate.isMainCab) break;
                    }
                }
                if (truck == null || dockable == null)
                {
                    Fail("代表存档中没有可停靠的海蛟号主舱 Dockable");
                    return;
                }

                _conditionalBase = targetBase;
                _conditionalTruck = truck;
                _conditionalBaseUid = UnityBaseWorld.BaseKey(targetBase);
                _conditionalBayUid = Plugin.UidOf(bay.transform);
                UniqueIdentifier truckId =
                    truck.GetComponentInParent<UniqueIdentifier>();
                _conditionalTruckUid = truckId != null ? truckId.Id : "";
                _actionResult = "bay=base:" + _conditionalBaseUid
                    + "|bay_uid=" + _conditionalBayUid
                    + "|bay_kind=moonpool|truck=" + _conditionalTruckUid;
                _conditionalBaseStage = 1;
                _conditionalBaseStageAt = now;
                Plugin.Log.LogInfo("BZM-E2E 已找到月池与海蛟号，准备对接: "
                    + _actionResult);
                return;
            }

            if (_conditionalBaseStage == 1)
            {
                if (now - _conditionalBaseStageAt < 1.0) return;
                VehicleDockingBay bay = FindDockingBay(_conditionalBaseUid);
                if (bay == null)
                {
                    Fail("控制室建造后找不到同一基地的月池对接舱");
                    return;
                }
                UniqueIdentifier truckId;
                if (!UniqueIdentifier.TryGetIdentifier(
                        _conditionalTruckUid, out truckId)
                    || truckId == null)
                {
                    Fail("月池对接前找不到海蛟号主舱身份");
                    return;
                }
                SeaTruckSegment truck =
                    truckId.GetComponentInParent<SeaTruckSegment>();
                Dockable dockable =
                    truck != null ? truck.GetComponentInParent<Dockable>() : null;
                if (truck == null || dockable == null)
                {
                    Fail("月池对接前找不到海蛟号 Dockable");
                    return;
                }
                _conditionalTruck = truck;
                bool before = dockable.isDocked;
                try
                {
                    System.Reflection.MethodInfo start =
                        typeof(Dockable).GetMethod(
                            "OnDockingStart",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic);
                    System.Reflection.MethodInfo dock =
                        typeof(VehicleDockingBay).GetMethod(
                            "Dock",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic);
                    if (start == null || dock == null)
                    {
                        Fail("月池停靠生命周期方法不存在");
                        return;
                    }
                    // 与 VehicleDockingBay.OnTriggerEnter 相同：普通月池
                    // 先走 OnDockingStart(true)，由原版 SeaTruckSegment
                    // 自动脱开车厢，再完成主舱停靠。
                    start.Invoke(dockable, new object[]
                    {
                        true, !bay.MoonpoolExpansionEnabled()
                    });
                    dock.Invoke(bay, new object[] { dockable });
                    System.Reflection.MethodInfo complete =
                        typeof(Dockable).GetMethod(
                            "OnDockingComplete",
                            System.Reflection.BindingFlags.Instance
                            | System.Reflection.BindingFlags.Public
                            | System.Reflection.BindingFlags.NonPublic);
                    if (complete != null)
                        complete.Invoke(dockable, null);
                }
                catch (Exception e)
                {
                    Exception root = e.InnerException ?? e;
                    Fail("月池对接调用失败: " + root.Message);
                    return;
                }
                _conditionalDock = "detach=native_moonpool"
                    + "|before=" + (before ? "1" : "0")
                    + "|immediate=" + (dockable.isDocked ? "1" : "0");
                _conditionalBaseStage = 2;
                _conditionalBaseStageAt = now;
                Plugin.Log.LogInfo("BZM-E2E 已调用月池对接: "
                    + _conditionalDock);
                return;
            }

            if (_conditionalBaseStage == 2)
            {
                if (now - _conditionalBaseStageAt < 3.0) return;
                UniqueIdentifier truckId;
                UniqueIdentifier.TryGetIdentifier(
                    _conditionalTruckUid, out truckId);
                Dockable dockable = truckId != null
                    ? truckId.GetComponentInParent<Dockable>() : null;
                bool docked = dockable != null && dockable.isDocked;
                _conditionalDock += dockable != null
                    ? "|after=" + (docked ? "1" : "0")
                    : "|after=missing";
                _actionResult += "|" + _conditionalDock;
                Plugin.Log.LogInfo("BZM-E2E 条件基地动作完成: "
                    + _actionResult);
                if (!docked)
                {
                    Fail("海蛟号调用 Dock 后仍未进入 docked 状态");
                    return;
                }
                Advance(Phase.AfterAction);
            }
        }

        private void TickControlRoom()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_controlRoomStage == 0)
            {
                Base[] bases = Resources.FindObjectsOfTypeAll<Base>();
                Base target = null;
                Int3 targetCell = default(Int3);
                for (int b = 0; b < bases.Length && target == null; b++)
                {
                    Base candidateBase = bases[b];
                    if (candidateBase == null || candidateBase.isGhost
                        || !candidateBase.gameObject.activeInHierarchy
                        || candidateBase.baseShape == null
                        || candidateBase.cells == null) continue;
                    Int3 shape = candidateBase.baseShape.ToInt3();
                    for (int y = 0; y < shape.y && target == null; y++)
                    for (int z = 0; z < shape.z && target == null; z++)
                    for (int x = 0; x < shape.x && target == null; x++)
                    {
                        int index = candidateBase.baseShape.GetIndex(
                            new Int3(x, y, z));
                        if (index < 0 || index >= candidateBase.cells.Length
                            || candidateBase.cells[index] != Base.CellType.Empty)
                            continue;
                        bool adjacent = false;
                        int[] dx = { 1, -1, 0, 0 };
                        int[] dz = { 0, 0, 1, -1 };
                        for (int d = 0; d < dx.Length; d++)
                        {
                            int nx = x + dx[d], nz = z + dz[d];
                            if (nx < 0 || nz < 0
                                || nx >= shape.x || nz >= shape.z) continue;
                            int ni = candidateBase.baseShape.GetIndex(
                                new Int3(nx, y, nz));
                            if (ni >= 0 && ni < candidateBase.cells.Length
                                && candidateBase.cells[ni] != Base.CellType.Empty)
                            {
                                adjacent = true;
                                break;
                            }
                        }
                        if (!adjacent) continue;
                        target = candidateBase;
                        // Base.SetCell 使用本地格坐标；Capture 输出时才加
                        // cellOffset 转成世界格。
                        targetCell = new Int3(x, y, z);
                    }
                }
                if (target == null)
                {
                    Fail("没有找到可放置控制室的真实基地");
                    return;
                }
                bool placed = target.SetCell(
                    targetCell, Base.CellType.ControlRoom);
                if (!placed)
                {
                    Fail("原版 Base.SetCell 未能放置 ControlRoom");
                    return;
                }
                _controlRoomBaseUid = UnityBaseWorld.BaseKey(target);
                UnityBaseWorld baseWorld = new UnityBaseWorld();
                BaseGeometrySnapshot rebuilt =
                    baseWorld.CaptureByKey(_controlRoomBaseUid);
                if (rebuilt == null
                    || !baseWorld.ApplySnapshot(rebuilt))
                {
                    Fail("控制室写入后完整几何恢复重建失败");
                    return;
                }
                _controlRoomCell = (targetCell.x + target.cellOffset.x).ToString(
                    CultureInfo.InvariantCulture) + ","
                    + (targetCell.y + target.cellOffset.y).ToString(
                        CultureInfo.InvariantCulture) + ","
                    + (targetCell.z + target.cellOffset.z).ToString(
                        CultureInfo.InvariantCulture);
                _controlRoomStage = 1;
                _controlRoomStageAt = now;
                _actionResult = "base=" + _controlRoomBaseUid
                    + "|cell=" + _controlRoomCell
                    + "|cell_type=11|set=1";
                Plugin.Log.LogInfo("BZM-E2E 创造模式控制室已放置: "
                    + _actionResult);
                return;
            }
            if (_controlRoomStage == 1)
            {
                if (now - _controlRoomStageAt < 2.0) return;
                int count = CountControlRooms(_controlRoomBaseUid);
                if (count <= 0)
                {
                    Fail("ControlRoom cell 已写入但原版未生成 BaseControlRoom");
                    return;
                }
                _actionResult += "|control_rooms=" + count;
                Plugin.Log.LogInfo("BZM-E2E 控制室实例化完成: "
                    + _actionResult);
                Advance(Phase.AfterAction);
            }
        }

        private static int CountControlRooms(string baseUid)
        {
            int count = 0;
            BaseControlRoom[] rooms =
                Resources.FindObjectsOfTypeAll<BaseControlRoom>();
            for (int i = 0; i < rooms.Length; i++)
            {
                BaseControlRoom room = rooms[i];
                if (room == null || !room.gameObject.scene.IsValid()
                    || !room.gameObject.activeInHierarchy) continue;
                Base b = room.GetComponentInParent<Base>();
                if (b != null && UnityBaseWorld.BaseKey(b) == baseUid)
                    count++;
            }
            return count;
        }

        private static VehicleDockingBay FindDockingBay(string baseUid)
        {
            VehicleDockingBay[] bays =
                Resources.FindObjectsOfTypeAll<VehicleDockingBay>();
            for (int i = 0; i < bays.Length; i++)
            {
                VehicleDockingBay bay = bays[i];
                if (bay == null || !bay.gameObject.scene.IsValid()
                    || !bay.gameObject.activeInHierarchy) continue;
                if (bay.MoonpoolExpansionEnabled()) continue;
                Base b = bay.GetComponentInParent<Base>();
                if (b != null && UnityBaseWorld.BaseKey(b) == baseUid)
                    return bay;
            }
            return null;
        }

        private void TickCreatureAttack()
        {
            string planPath = Path.Combine(_directory, "attack-plan.txt");
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (!File.Exists(planPath))
            {
                if (_attackWaitingSince == 0.0) _attackWaitingSince = now;
                bool host = _role == "host";
                if (!host && now - _attackWaitingSince < 2.0) return;
                string candidate = _plugin.PickCreatureAttackCandidateForTest();
                if (string.IsNullOrEmpty(candidate))
                {
                    if (host) return;
                    Fail("没有找到本客户端拥有的攻击性大型生物");
                    return;
                }
                WriteAtomic(planPath, _role + "|" + candidate + "\n");
                Plugin.Log.LogInfo("BZM-E2E 攻击测试计划 " + _role + ": " + candidate);
                return;
            }
            string[] plan = ReadTextIfExists(planPath).Trim().Split('|');
            if (plan.Length < 7)
            {
                Fail("攻击测试计划格式错误: " + ReadTextIfExists(planPath));
                return;
            }
            _attackOwnerRole = plan[0];
            _attackUid = plan[1];
            bool force = _role == _attackOwnerRole;
            _attackPrepare = _plugin.PrepareCreatureAttackForTest(
                _attackUid, plan[4], plan[5], plan[6], force);
            if (string.IsNullOrEmpty(_attackPrepare))
            {
                Fail("无法准备真实攻击链 owner=" + _attackOwnerRole);
                return;
            }
            _attackBefore = _plugin.CaptureCreatureAttackForTest(_attackUid);
            string damageProbe =
                _plugin.ProbeCreatureAttackDamageForTest(_attackUid);
            _actionResult = "owner=" + _attackOwnerRole + ";uid=" + _attackUid
                + ";name=" + plan[2] + ";size=" + plan[3]
                + ";prepare=" + _attackPrepare
                + ";damage_probe=" + damageProbe;
            Plugin.Log.LogInfo("BZM-E2E 攻击测试开始 " + _actionResult);
            Advance(Phase.AfterAction);
        }

        private void TickCreatureMissingTarget()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_role == "host")
            {
                if (_missingTargetStage == 0)
                {
                    string candidate =
                        _plugin.PickCreatureAttackCandidateForTest();
                    string[] parts = candidate.Split('|');
                    if (parts.Length < 6 || string.IsNullOrEmpty(parts[0]))
                    {
                        Fail("没有找到由 host 持有且可注入失效目标的攻击性生物");
                        return;
                    }
                    _missingTargetUid = parts[0];
                    string injected = _plugin.InjectCreatureMissingTargetForTest(
                        _missingTargetUid);
                    if (injected != _missingTargetUid)
                    {
                        Fail("无法注入已销毁的目标对象");
                        return;
                    }
                    WriteAtomic(
                        Path.Combine(_directory, "missing-target-plan.txt"),
                        _role + "|" + _missingTargetUid + "\n");
                    _missingTargetStage = 1;
                    _missingTargetStageAt = now;
                    Plugin.Log.LogInfo(
                        "BZM-E2E 已注入失效目标 uid=" + _missingTargetUid);
                    return;
                }

                string safe = CaptureSafeMissingTarget(_missingTargetUid);
                if (string.IsNullOrEmpty(safe))
                {
                    if (now - _missingTargetStageAt > 8.0)
                        Fail("失效目标未捕获为安全降级状态");
                    return;
                }
                // Let the owner publish the cleared target/zero aggression
                // before yielding simulation authority to the guest.
                if (now - _missingTargetStageAt < 3.0) return;
                if (!_plugin.ReleaseAndYieldCreatureSimulationForTest(
                        _missingTargetUid, 10.0))
                {
                    Fail("无法释放失效目标 creature 的本地 simulation owner");
                    return;
                }
                _actionResult = "uid=" + _missingTargetUid
                    + ";source=host;injected=1;released=1;" + safe;
                Plugin.Log.LogInfo(
                    "BZM-E2E 已安全降级并释放 creature: " + _actionResult);
                Advance(Phase.AfterAction);
                return;
            }

            if (_role != "guest") return;
            if (_missingTargetStage == 0)
            {
                if (_missingTargetStageAt == 0.0)
                    _missingTargetStageAt = now;
                string raw = ReadTextIfExists(Path.Combine(
                    _directory, "missing-target-plan.txt")).Trim();
                string[] plan = raw.Split('|');
                if (plan.Length != 2 || plan[0] != "host"
                    || string.IsNullOrEmpty(plan[1]))
                {
                    if (now - _missingTargetStageAt > 40.0)
                        Fail("等待 host 失效目标计划超时");
                    return;
                }
                _missingTargetUid = plan[1];
                _missingTargetStage = 1;
                _missingTargetStageAt = now;
                return;
            }
            if (!_plugin.IsLocalSimulationOwnerForTest(
                    "creature:" + _missingTargetUid))
            {
                if (_missingTargetStage == 1
                    && now - _missingTargetStageAt > 30.0)
                    Fail("guest 未在期限内接管失效目标 creature");
                return;
            }
            if (_missingTargetStage == 1)
            {
                _missingTargetStage = 2;
                _missingTargetStageAt = now;
            }
            string guestSafe = CaptureSafeMissingTarget(_missingTargetUid);
            if (string.IsNullOrEmpty(guestSafe))
            {
                if (now - _missingTargetStageAt > 8.0)
                    Fail("guest 接管后没有捕获安全降级的目标状态");
                return;
            }
            _actionResult = "uid=" + _missingTargetUid
                + ";source=guest;owner=guest;" + guestSafe;
            Plugin.Log.LogInfo(
                "BZM-E2E 新 owner 保持安全降级: " + _actionResult);
            Advance(Phase.AfterAction);
        }

        private string CaptureSafeMissingTarget(string uid)
        {
            List<DurableEntityObservation> entities =
                _plugin.CaptureDurableEntitiesForTest();
            for (int i = 0; i < entities.Count; i++)
            {
                DurableEntityObservation entity = entities[i];
                if (entity == null || entity.Kind != "creature"
                    || entity.Uid != uid || entity.Fields == null)
                    continue;
                string kind, targetUid, locked, aggression;
                if (!entity.Fields.TryGetValue("target_kind", out kind)
                    || !entity.Fields.TryGetValue("target_uid", out targetUid)
                    || !entity.Fields.TryGetValue("target_locked", out locked)
                    || !entity.Fields.TryGetValue("aggression", out aggression))
                    return "";
                if (kind != "none" || targetUid != "" || locked != "0"
                    || aggression != "0")
                    return "";
                return "target_kind=" + kind + ";target_uid=" + targetUid
                    + ";target_locked=" + locked
                    + ";aggression=" + aggression;
            }
            return "";
        }

        private void TickVehicleEntryHold()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_vehicleEntryStage == 0)
            {
                _vehicleEntryUid = _plugin.RequestSeaTruckDriveForTest();
                if (string.IsNullOrEmpty(_vehicleEntryUid))
                {
                    Fail("没有找到可通过原版方向盘进入的海蛟号主舱");
                    return;
                }
                _vehicleEntryAt = now;
                _vehicleEntryStage = 1;
                return;
            }
            if (_vehicleEntryStage == 1)
            {
                if (_plugin.Motion.IsLocalVehicleBeingDrivenForDurable(
                        _vehicleEntryUid))
                {
                    _vehicleEntryDrivingAt = now;
                    _vehicleEntryAt = now;
                    _vehicleEntryStage = 2;
                    return;
                }
                if (now - _vehicleEntryAt > 8.0)
                    Fail("主机申请独占驾驶权后没有通过原版入口坐进驾驶位");
                return;
            }
            if (_vehicleEntryStage == 2)
            {
                // Deliberately send no vehicle renewal while holding the
                // seat. Sticky server ownership must survive past the old
                // 12-second transient TTL before the guest tries to enter.
                if (now - _vehicleEntryAt < 13.5) return;
                WriteAtomic(Path.Combine(
                    _directory, "vehicle-entry-host.txt"), "1");
                _vehicleEntryAt = now;
                _vehicleEntryStage = 3;
                return;
            }
            if (_vehicleEntryStage == 3)
            {
                if (!File.Exists(Path.Combine(
                        _directory, "vehicle-entry-guest.txt")))
                {
                    if (now - _vehicleEntryAt > 12.0)
                        Fail("等待客机尝试抢驾驶位超时");
                    return;
                }
                bool stillDriving =
                    _plugin.Motion.IsLocalVehicleBeingDrivenForDurable(
                        _vehicleEntryUid);
                _actionResult = "uid=" + _vehicleEntryUid
                    + ";piloted=" + (stillDriving ? "1" : "0")
                    + ";held=" + (now - _vehicleEntryDrivingAt)
                        .ToString("F1", CultureInfo.InvariantCulture);
                if (!stillDriving)
                {
                    Fail("客机被拒绝后主机反而丢失了驾驶位");
                    return;
                }
                Advance(Phase.AfterAction);
            }
        }

        private void TickVehicleEntryDeny()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_vehicleEntryStage == 0)
            {
                if (!File.Exists(Path.Combine(
                        _directory, "vehicle-entry-host.txt")))
                    return;
                _vehicleEntryUid = _plugin.RequestSeaTruckDriveForTest();
                if (string.IsNullOrEmpty(_vehicleEntryUid))
                {
                    Fail("客机没有找到可尝试进入的海蛟号主舱");
                    return;
                }
                _vehicleEntryDenialsBefore =
                    _plugin.VehicleEntryDenialCountForTest;
                _vehicleEntryAt = now;
                _vehicleEntryStage = 1;
                return;
            }
            if (_vehicleEntryStage != 1) return;
            int denied = _plugin.VehicleEntryDenialCountForTest
                - _vehicleEntryDenialsBefore;
            if (denied <= 0)
            {
                if (now - _vehicleEntryAt > 8.0)
                    Fail("客机抢驾驶位没有收到服务器 SIM_DENIED");
                return;
            }
            bool piloted = _plugin.Motion.IsLocalVehicleBeingDrivenForDurable(
                _vehicleEntryUid);
            _actionResult = "uid=" + _vehicleEntryUid
                + ";piloted=" + (piloted ? "1" : "0")
                + ";denials=" + denied.ToString(
                    CultureInfo.InvariantCulture);
            WriteAtomic(Path.Combine(
                _directory, "vehicle-entry-guest.txt"), _actionResult);
            if (piloted)
            {
                Fail("客机收到 SIM_DENIED 后仍进入了驾驶位");
                return;
            }
            Advance(Phase.AfterAction);
        }

        private void TickVehicleRestingPhysics()
        {
            double now = Plugin.Clock.Elapsed.TotalSeconds;
            if (_vehiclePhysicsStage == 0)
            {
                _vehicleIdleStart = CaptureVehiclePositions();
                _vehiclePhysicsAt = now;
                _vehiclePhysicsStage = 1;
                return;
            }
            if (_vehiclePhysicsStage == 1)
            {
                if (now - _vehiclePhysicsAt < 3.0) return;
                _vehicleIdleDrift = CaptureVehicleDrift(
                    _vehicleIdleStart);
                if (_vehicleIdleDrift > 0.5f)
                {
                    Fail("停靠/无人静置场景的海蛟号发生漂移 "
                        + _vehicleIdleDrift.ToString("F2",
                            CultureInfo.InvariantCulture)
                        + " uid=" + _vehicleDriftUid);
                    return;
                }
                _vehiclePhysicsUid =
                    _plugin.UndockExosuitForTest();
                UniqueIdentifier dockedUi;
                if (string.IsNullOrEmpty(_vehiclePhysicsUid)
                    || !UniqueIdentifier.TryGetIdentifier(
                        _vehiclePhysicsUid, out dockedUi)
                    || dockedUi == null)
                {
                    Fail("没有找到可脱离月池的海虾号");
                    return;
                }
                _vehiclePhysicsStartY =
                    dockedUi.transform.position.y;
                _vehiclePhysicsAt = now;
                _vehiclePhysicsStage = 2;
                return;
            }
            if (_vehiclePhysicsStage != 2) return;
            if (now - _vehiclePhysicsAt < 5.0) return;
            UniqueIdentifier fallingUi;
            if (!UniqueIdentifier.TryGetIdentifier(
                    _vehiclePhysicsUid, out fallingUi)
                || fallingUi == null)
            {
                Fail("脱离后的海虾号对象消失");
                return;
            }
            float drop = _vehiclePhysicsStartY
                - fallingUi.transform.position.y;
            _actionResult = "seaTruck_idle="
                + _vehicleIdleDrift.ToString("F3",
                    CultureInfo.InvariantCulture)
                + "|exosuit=" + _vehiclePhysicsUid
                + "|drop=" + drop.ToString("F3",
                    CultureInfo.InvariantCulture);
            if (drop < 0.2f)
            {
                Fail("脱离后的无人海虾号没有受重力下沉: "
                    + drop.ToString("F3", CultureInfo.InvariantCulture));
                return;
            }
            Advance(Phase.AfterAction);
        }

        private void Advance(Phase phase)
        {
            _phase = phase;
            _phaseAt = Plugin.Clock.Elapsed.TotalSeconds;
            Plugin.Log.LogInfo("BZM-E2E phase=" + phase);
        }

        private bool LoadMachinePlan()
        {
            if (!string.IsNullOrEmpty(_machinePlanUid)) return true;
            string raw = ReadTextIfExists(
                Path.Combine(_directory, "machine-plan.txt")).Trim();
            string[] parts = raw.Split('|');
            if (parts.Length != 3
                || string.IsNullOrEmpty(parts[0])
                || !int.TryParse(parts[1], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out _machinePlanRecipe)
                || !float.TryParse(parts[2], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out _machinePlanDuration)
                || _machinePlanDuration <= 0f)
                return false;
            _machinePlanUid = parts[0];
            return true;
        }

        private void MachineActionDiag(int stage, string message)
        {
            if (_machineActionStage == stage) return;
            _machineActionStage = stage;
            WriteAtomic(Path.Combine(
                _directory, "machine-action-" + _role + ".txt"),
                stage.ToString(CultureInfo.InvariantCulture) + " " + message);
        }

        private bool IsPersistentScenario
        {
            get
            {
                return _scenario == "persistent-world"
                    || _scenario == "persistent-newgame"
                    || _scenario == "persistent-handoff"
                    || _scenario == "persistent-conflict"
                    || _scenario == "persistent-p1"
                    || _scenario == "persistent-spatial"
                    || _scenario == "persistent-playerstate"
                    || _scenario == "persistent-ai"
                    || _scenario == "persistent-seatruck"
                    || _scenario == "persistent-seatruck-fault"
                    || _scenario == "persistent-seatruck-ride"
                    || _scenario == "persistent-seatruck-passenger"
                    || _scenario == "persistent-vehicle-entry"
                    || _scenario == "persistent-idle-physics"
                    || _scenario == "persistent-machines"
                    || _scenario == "persistent-machine-conflict"
                    || _scenario == "persistent-machine-takeover"
                    || _scenario == "persistent-machine-runtime"
                    || _scenario == "persistent-machine-complete"
                    || _scenario == "persistent-four-players"
                    || _scenario == "persistent-resync-storm"
                    || _scenario == "persistent-attack"
                    || _scenario == "persistent-attack-missing"
                    || _scenario == "persistent-conditional-base"
                    || _scenario == "persistent-control-room";
            }
        }

        private void Fail(string message)
        {
            _error = message;
            _phase = Phase.Done;
            _phaseAt = Plugin.Clock.Elapsed.TotalSeconds;
            Plugin.Log.LogWarning("BZM-E2E " + message);
        }

        private void Report()
        {
            _reported = true;
            StringBuilder json = new StringBuilder();
            json.Append("{\n");
            json.Append("  \"ok\": ").Append(string.IsNullOrEmpty(_error) ? "true" : "false").Append(",\n");
            json.Append("  \"error\": ").Append(Quote(_error)).Append(",\n");
            json.Append("  \"role\": ").Append(Quote(_role)).Append(",\n");
            json.Append("  \"scenario\": ").Append(Quote(_scenario)).Append(",\n");
            json.Append("  \"room_id\": ").Append(Quote(_ui != null ? _ui.RoomId : "")).Append(",\n");
            json.Append("  \"world_id\": ").Append(Quote(
                _ui != null ? _ui.WorldSessionId : "")).Append(",\n");
            json.Append("  \"player_id\": ").Append(_plugin.NetworkPlayerId).Append(",\n");
            json.Append("  \"action\": ").Append(Quote(_action)).Append(",\n");
            json.Append("  \"action_result\": ").Append(Quote(_actionResult)).Append(",\n");
            json.Append("  \"machine_blocked_updates\": ")
                .Append(_plugin.BlockedMachineUpdatesForTest).Append(",\n");
            json.Append("  \"filtration_blocked_updates\": ")
                .Append(_plugin.BlockedFiltrationUpdatesForTest).Append(",\n");
            json.Append("  \"bio_reactor_blocked_updates\": ")
                .Append(_plugin.BlockedBioReactorUpdatesForTest).Append(",\n");
            json.Append("  \"nuclear_reactor_blocked_updates\": ")
                .Append(_plugin.BlockedNuclearReactorUpdatesForTest).Append(",\n");
            json.Append("  \"machine_runtime_before\": ")
                .Append(Quote(_machineRuntimeBefore)).Append(",\n");
            json.Append("  \"machine_runtime_after\": ")
                .Append(Quote(_machineRuntimeAfter)).Append(",\n");
            json.Append("  \"container_mutation_messages\": ")
                .Append(_containers.ReceivedMutationCountForTest).Append(",\n");
            json.Append("  \"spatial_isolation_messages\": ")
                .Append(_spatialIsolationMessages).Append(",\n");
            json.Append("  \"spatial_cross_region_checked\": ")
                .Append(_spatialCrossRegionChecked ? "true" : "false").Append(",\n");
            if (_action == "attack")
            {
                json.Append("  \"attack_owner_role\": ")
                    .Append(Quote(_attackOwnerRole)).Append(",\n");
                json.Append("  \"attack_uid\": ")
                    .Append(Quote(_attackUid)).Append(",\n");
                json.Append("  \"attack_prepare\": ")
                    .Append(Quote(_attackPrepare)).Append(",\n");
                json.Append("  \"attack_before\": ")
                    .Append(Quote(_attackBefore)).Append(",\n");
                json.Append("  \"attack_after\": ")
                    .Append(Quote(_plugin.CaptureCreatureAttackForTest(_attackUid)))
                    .Append(",\n");
            }
            json.Append("  \"spatial_targets\": [");
            for (int i = 0; i < _spatialTargets.Count; i++)
            {
                if (i > 0) json.Append(',');
                SpatialTarget target = _spatialTargets[i];
                json.Append("\n    {\"index\":").Append(target.Index)
                    .Append(",\"role\":").Append(Quote(target.Role))
                    .Append(",\"uid\":").Append(Quote(target.Uid))
                    .Append(",\"position\":");
                AppendVector(json, target.Position);
                json.Append('}');
            }
            json.Append("\n  ],\n  \"spatial_checks\": [");
            for (int i = 0; i < _spatialChecks.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(Quote(_spatialChecks[i]));
            }
            json.Append("],\n");
            AppendSimulationOwnership(json);
            json.Append("  \"seatruck_topology_generation\": ")
                .Append(_plugin.SeaTruckTopologyGenerationForTest).Append(",\n");
            json.Append("  \"seatruck_topology_groups\": ")
                .Append(_plugin.SeaTruckTopologyGroupCountForTest).Append(",\n");
            json.Append("  \"seatruck_rollback_successes\": ")
                .Append(_plugin.SeaTruckRollbackSuccessCountForTest).Append(",\n");
            json.Append("  \"seatruck_topology\": ")
                .Append(Quote(_plugin.CaptureSeaTruckTopologyForTest())).Append(",\n");
            json.Append("  \"lease_denials\": ").Append(_plugin.LeaseDenialCountForTest).Append(",\n");
            json.Append("  \"vehicle_entry_denials\": ")
                .Append(_plugin.VehicleEntryDenialCountForTest).Append(",\n");
            json.Append("  \"vehicle_idle_drift\": ")
                .Append(_vehicleIdleDrift.ToString("R",
                    CultureInfo.InvariantCulture)).Append(",\n");
            json.Append("  \"vehicle_idle_drift_uid\": ")
                .Append(Quote(_vehicleDriftUid)).Append(",\n");
            json.Append("  \"vehicle_exosuit_debug\": ")
                .Append(Quote(CaptureExosuitDebug())).Append(",\n");
            json.Append("  \"identity\": ")
                .Append(Quote(_plugin.NetworkPlayerIdentity)).Append(",\n");
            json.Append("  \"display_name\": ")
                .Append(Quote(_plugin.NetworkPlayerName)).Append(",\n");
            json.Append("  \"identity_source\": ")
                .Append(Quote(_plugin.NetworkIdentitySourceForTest)).Append(",\n");
            json.Append("  \"identity_file\": ")
                .Append(Quote(_plugin.LocalIdentityPathForTest)).Append(",\n");
            json.Append("  \"identity_outcome\": ")
                .Append(Quote(_plugin.LocalIdentityOutcomeForTest)).Append(",\n");
            AppendPlayerPosition(json);
            AppendEntityPositions(json, "container_positions",
                _containers.CaptureEntityPositionsForTest(), true);
            AppendEntityPositions(json, "energy_positions",
                _energy.CaptureEntityPositionsForTest(), true);
            AppendBaseGeometry(json);
            AppendDurableEntities(json);
            AppendConditionalAudit(json);
            json.Append("  \"player_state\": ")
                .Append(Quote(_plugin.CapturePlayerStateForTest())).Append(",\n");
            if (_scenario == "identity")
            {
                json.Append("  \"identity_only\": true\n}\n");
                WriteAtomic(Path.Combine(_directory, "result-" + _role + ".json"),
                    json.ToString());
                Plugin.Log.LogInfo("BZM-E2E identity 结果已写入 result-identity.json");
                return;
            }
            json.Append("  \"containers\": [");

            FiltrationOutputTrace.MarkSnapshot();
            List<SyncContainerSnapshot> containers = _containers.CaptureDebugState();
            for (int c = 0; c < containers.Count; c++)
            {
                if (c > 0) json.Append(',');
                SyncContainerSnapshot container = containers[c];
                List<SyncContainerItem> items = new List<SyncContainerItem>(container.Items);
                items.Sort(delegate(SyncContainerItem a, SyncContainerItem b)
                {
                    return string.CompareOrdinal(a.ItemUid, b.ItemUid);
                });
                json.Append("\n    {\"uid\":").Append(Quote(container.ContainerUid));
                json.Append(",\"items\":[");
                for (int i = 0; i < items.Count; i++)
                {
                    if (i > 0) json.Append(',');
                    json.Append("{\"uid\":").Append(Quote(items[i].ItemUid));
                    json.Append(",\"tech\":").Append(items[i].TechType);
                    json.Append(",\"slot\":").Append(Quote(items[i].Slot)).Append('}');
                }
                json.Append("]}");
            }
            json.Append("\n  ],\n");
            AppendContainerAudit(json);
            json.Append("  \"energy\": [");
            List<SyncEnergySlot> energy = _energy.CaptureDebugState();
            energy.Sort(delegate(SyncEnergySlot a, SyncEnergySlot b)
            {
                return string.CompareOrdinal(a.Key, b.Key);
            });
            for (int i = 0; i < energy.Count; i++)
            {
                if (i > 0) json.Append(',');
                SyncEnergySlot slot = energy[i];
                json.Append("\n    {\"owner\":").Append(Quote(slot.OwnerUid));
                json.Append(",\"index\":").Append(slot.ComponentIndex);
                json.Append(",\"battery\":").Append(Quote(slot.BatteryUid));
                json.Append(",\"tech\":").Append(slot.TechType);
                json.Append(",\"charge\":")
                    .Append(slot.Charge.ToString("R", CultureInfo.InvariantCulture))
                    .Append('}');
            }
            json.Append("\n  ],\n  \"runtime\": {");
            AppendRuntimeMap(json, "time", UnityWorldRuntime.TimeDomain, false);
            AppendRuntimeMap(json, "known_tech", UnityWorldRuntime.KnownTechDomain, false);
            AppendRuntimeMap(json, "story_goals", UnityWorldRuntime.StoryGoalDomain, false);
            AppendRuntimeMap(json, "pda_log", UnityWorldRuntime.PdaLogDomain, false);
            AppendRuntimeMap(json, "encyclopedia", UnityWorldRuntime.EncyclopediaDomain, true);
            json.Append("\n  }\n}\n");
            WriteAtomic(Path.Combine(_directory, "result-" + _role + ".json"), json.ToString());
            Plugin.Log.LogInfo("BZM-E2E 结果已写入 result-" + _role + ".json"
                + (string.IsNullOrEmpty(_error) ? "" : " error=" + _error));
        }

        private void AppendContainerAudit(StringBuilder json)
        {
            List<SyncContainerSnapshot> snapshots =
                _containers.CaptureDebugState();
            snapshots.Sort(delegate(
                SyncContainerSnapshot a, SyncContainerSnapshot b)
            {
                return string.CompareOrdinal(a.ContainerUid, b.ContainerUid);
            });
            json.Append("  \"container_audit\": [");
            for (int i = 0; i < snapshots.Count; i++)
            {
                if (i > 0) json.Append(',');
                SyncContainerSnapshot snapshot = snapshots[i];
                UniqueIdentifier ui = null;
                UniqueIdentifier.TryGetIdentifier(snapshot.ContainerUid, out ui);
                int equipmentSlots = 0;
                for (int k = 0; k < snapshot.Items.Count; k++)
                    if (!string.IsNullOrEmpty(snapshot.Items[k].Slot))
                        equipmentSlots++;
                json.Append("\n    {\"uid\":")
                    .Append(Quote(snapshot.ContainerUid))
                    .Append(",\"kind\":")
                    .Append(Quote(ClassifyContainer(ui)))
                    .Append(",\"items\":").Append(snapshot.Items.Count)
                    .Append(",\"equipment_slots\":").Append(equipmentSlots)
                    .Append('}');
            }
            json.Append("\n  ],\n");
        }

        private static void AppendConditionalAudit(StringBuilder json)
        {
            List<string> controlBases = new List<string>();
            BaseControlRoom[] rooms =
                Resources.FindObjectsOfTypeAll<BaseControlRoom>();
            for (int i = 0; i < rooms.Length; i++)
            {
                BaseControlRoom room = rooms[i];
                if (room == null || !room.gameObject.scene.IsValid()
                    || !room.gameObject.activeInHierarchy) continue;
                Base b = room.GetComponentInParent<Base>();
                string key = b != null ? UnityBaseWorld.BaseKey(b) : "";
                if (!string.IsNullOrEmpty(key) && !controlBases.Contains(key))
                    controlBases.Add(key);
            }
            controlBases.Sort(StringComparer.Ordinal);
            int dockingBays = 0;
            VehicleDockingBay[] bays =
                Resources.FindObjectsOfTypeAll<VehicleDockingBay>();
            for (int i = 0; i < bays.Length; i++)
            {
                VehicleDockingBay bay = bays[i];
                if (bay != null && bay.gameObject.scene.IsValid()
                    && bay.gameObject.activeInHierarchy) dockingBays++;
            }
            json.Append("  \"conditional_audit\": {\"control_room_bases\":[");
            for (int i = 0; i < controlBases.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(Quote(controlBases[i]));
            }
            json.Append("],\"docking_bays\":").Append(dockingBays).Append("},\n");
        }

        private static string ClassifyContainer(UniqueIdentifier ui)
        {
            if (ui == null) return "missing";
            if (ui.GetComponentInParent<Exosuit>() != null)
                return "exosuit";
            if (ui.GetComponentInParent<SeaTruckSegment>() != null)
            {
                Component[] components =
                    ui.GetComponentsInParent<Component>(true);
                for (int i = 0; i < components.Length; i++)
                {
                    if (components[i] != null
                        && components[i].GetType().Name.IndexOf(
                            "StorageModule", StringComparison.OrdinalIgnoreCase) >= 0)
                        return "seatruck_storage_module";
                }
                return "seatruck";
            }
            if (ui.GetComponentInParent<FiltrationMachine>() != null)
                return "filtration_machine";
            if (ui.GetComponentInParent<BaseBioReactor>() != null)
                return "bio_reactor";
            if (ui.GetComponentInParent<BaseNuclearReactor>() != null)
                return "nuclear_reactor";
            if (ui.GetComponentInParent<Fabricator>() != null)
                return "fabricator";
            if (ui.GetComponentInParent<BaseUpgradeConsole>() != null)
                return "base_upgrade_console";
            if (ui.GetComponentInParent<Planter>() != null)
                return "planter";
            if (ui.GetComponentInParent<StorageContainer>() != null)
                return "storage_container";
            return "shared_container";
        }

        private void AppendPlayerPosition(StringBuilder json)
        {
            json.Append("  \"player_position\": ");
            UnityEngine.Vector3 position;
            if (_plugin.TryGetLocalPlayerPositionForTest(out position))
            {
                AppendVector(json, position);
            }
            else
            {
                json.Append("null");
            }
            json.Append(",\n");
        }

        private static void AppendEntityPositions(
            StringBuilder json, string name,
            List<WorldEntityPosition> positions, bool comma)
        {
            json.Append("  ").Append(Quote(name)).Append(": [");
            bool first = true;
            if (positions != null)
            {
                for (int i = 0; i < positions.Count; i++)
                {
                    WorldEntityPosition sample = positions[i];
                    if (sample == null) continue;
                    if (!first) json.Append(',');
                    first = false;
                    json.Append("\n    {\"kind\":").Append(Quote(sample.Kind))
                        .Append(",\"uid\":").Append(Quote(sample.Uid))
                        .Append(",\"active\":")
                        .Append(sample.ActiveInHierarchy ? "true" : "false")
                        .Append(",\"root\":").Append(Quote(sample.RootName))
                        .Append(",\"scene\":").Append(Quote(sample.SceneName))
                        .Append(",\"position\":");
                    AppendVector(json, sample.Position);
                    json.Append('}');
                }
            }
            json.Append("\n  ]").Append(comma ? ",\n" : "\n");
        }

        private static void AppendVector(
            StringBuilder json, UnityEngine.Vector3 position)
        {
            json.Append('[')
                .Append(position.x.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(position.y.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                .Append(position.z.ToString("R", CultureInfo.InvariantCulture)).Append(']');
        }

        private void AppendBaseGeometry(StringBuilder json)
        {
            json.Append("  \"base_geometry\": [");
            List<BaseGeometrySnapshot> bases = _plugin.CaptureBaseGeometryForTest();
            for (int i = 0; i < bases.Count; i++)
            {
                if (i > 0) json.Append(',');
                BaseGeometrySnapshot baseState = bases[i];
                BaseGeometryMeta meta = baseState.Meta;
                json.Append("\n    {\"key\":").Append(Quote(meta.BaseKey))
                    .Append(",\"shape\":[").Append(meta.ShapeX).Append(',')
                    .Append(meta.ShapeY).Append(',').Append(meta.ShapeZ).Append("]")
                    .Append(",\"offset\":[").Append(meta.OffsetX).Append(',')
                    .Append(meta.OffsetY).Append(',').Append(meta.OffsetZ).Append("]")
                    .Append(",\"cells\":[");
                for (int c = 0; c < baseState.Cells.Count; c++)
                {
                    if (c > 0) json.Append(',');
                    BaseCellState cell = baseState.Cells[c];
                    json.Append('[').Append(cell.X).Append(',').Append(cell.Y)
                        .Append(',').Append(cell.Z).Append(',').Append(cell.CellType)
                        .Append(',').Append(cell.Link).Append(',').Append(cell.Mask)
                        .Append(',').Append(cell.IsGlass ? "true" : "false").Append(']');
                }
                json.Append("]}");
            }
            json.Append("\n  ],\n");
        }

        private void AppendDurableEntities(StringBuilder json)
        {
            json.Append("  \"durable_entities\": [");
            List<DurableEntityObservation> entities =
                _plugin.CaptureDurableEntitiesForTest();
            entities.Sort(delegate(DurableEntityObservation a, DurableEntityObservation b)
            {
                int kind = string.CompareOrdinal(a.Kind, b.Kind);
                return kind != 0 ? kind : string.CompareOrdinal(a.Uid, b.Uid);
            });
            for (int i = 0; i < entities.Count; i++)
            {
                if (i > 0) json.Append(',');
                DurableEntityObservation entity = entities[i];
                json.Append("\n    {\"kind\":").Append(Quote(entity.Kind))
                    .Append(",\"uid\":").Append(Quote(entity.Uid)).Append(",\"fields\":{");
                List<string> keys = new List<string>(entity.Fields.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int f = 0; f < keys.Count; f++)
                {
                    if (f > 0) json.Append(',');
                    json.Append(Quote(keys[f])).Append(':')
                        .Append(Quote(entity.Fields[keys[f]]));
                }
                json.Append("}}");
            }
            json.Append("\n  ],\n");
        }

        private void AppendSimulationOwnership(StringBuilder json)
        {
            List<SimulationOwnershipSnapshot> owners =
                _plugin.CaptureSimulationOwnershipForTest();
            json.Append("  \"simulation_ownership\": [");
            for (int i = 0; i < owners.Count; i++)
            {
                if (i > 0) json.Append(',');
                SimulationOwnershipSnapshot owner = owners[i];
                json.Append("\n    {\"entity\":").Append(Quote(owner.Entity))
                    .Append(",\"player_id\":").Append(owner.PlayerId)
                    .Append(",\"identity\":").Append(Quote(owner.Identity))
                    .Append(",\"kind\":").Append(Quote(owner.Kind))
                    .Append(",\"epoch\":").Append(owner.Epoch)
                    .Append(",\"age\":")
                    .Append(owner.AgeSeconds.ToString("R", CultureInfo.InvariantCulture))
                    .Append(",\"local\":").Append(owner.Local ? "true" : "false")
                    .Append('}');
            }
            json.Append("\n  ],\n");
        }

        private void AppendRuntimeMap(StringBuilder json, string name,
            string domain, bool last)
        {
            Dictionary<string, string> map = _runtime.CaptureDebug(domain);
            List<string> keys = new List<string>(map.Keys);
            keys.Sort(StringComparer.Ordinal);
            json.Append("\n    ").Append(Quote(name)).Append(": {");
            for (int i = 0; i < keys.Count; i++)
            {
                if (i > 0) json.Append(',');
                json.Append(Quote(keys[i])).Append(':').Append(Quote(map[keys[i]]));
            }
            json.Append(last ? "}" : "},");
        }

        private void PrepareDirectory()
        {
            Directory.CreateDirectory(_directory);
            DeleteIfExists(Path.Combine(_directory, "result-" + _role + ".json"));
            DeleteIfExists(Path.Combine(_directory, "ready-" + _role + ".txt"));
        }

        private static void WriteAtomic(string path, string contents)
        {
            string temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, contents, new UTF8Encoding(false));
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        private static Dictionary<string, UnityEngine.Vector3>
            CaptureVehiclePositions()
        {
            Dictionary<string, UnityEngine.Vector3> result =
                new Dictionary<string, UnityEngine.Vector3>(
                    StringComparer.Ordinal);
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null) continue;
                string uid = Plugin.UidOf(segment.transform);
                if (!string.IsNullOrEmpty(uid))
                    result[uid] = segment.transform.position;
            }
            Exosuit[] suits =
                UnityEngine.Object.FindObjectsOfType<Exosuit>();
            for (int i = 0; i < suits.Length; i++)
            {
                if (suits[i] == null) continue;
                string uid = Plugin.UidOf(suits[i].transform);
                if (!string.IsNullOrEmpty(uid))
                    result[uid] = suits[i].transform.position;
            }
            Hoverbike[] bikes =
                UnityEngine.Object.FindObjectsOfType<Hoverbike>();
            for (int i = 0; i < bikes.Length; i++)
            {
                if (bikes[i] == null) continue;
                string uid = Plugin.UidOf(bikes[i].transform);
                if (!string.IsNullOrEmpty(uid))
                    result[uid] = bikes[i].transform.position;
            }
            return result;
        }

        private float CaptureVehicleDrift(
            Dictionary<string, UnityEngine.Vector3> start)
        {
            if (start == null || start.Count == 0) return 0f;
            float maximum = 0f;
            SeaTruckSegment[] segments =
                UnityEngine.Object.FindObjectsOfType<SeaTruckSegment>();
            for (int i = 0; i < segments.Length; i++)
            {
                SeaTruckSegment segment = segments[i];
                if (segment == null) continue;
                string uid = Plugin.UidOf(segment.transform);
                UnityEngine.Vector3 previous;
                if (!start.TryGetValue(uid, out previous)) continue;
                float distance = UnityEngine.Vector3.Distance(
                    previous, segment.transform.position);
                if (distance > maximum)
                {
                    maximum = distance;
                    _vehicleDriftUid = uid;
                }
            }
            Exosuit[] suits =
                UnityEngine.Object.FindObjectsOfType<Exosuit>();
            for (int i = 0; i < suits.Length; i++)
            {
                if (suits[i] == null) continue;
                string uid = Plugin.UidOf(suits[i].transform);
                UnityEngine.Vector3 previous;
                if (!start.TryGetValue(uid, out previous)) continue;
                float distance = UnityEngine.Vector3.Distance(
                    previous, suits[i].transform.position);
                if (distance > maximum)
                {
                    maximum = distance;
                    _vehicleDriftUid = uid;
                }
            }
            Hoverbike[] bikes =
                UnityEngine.Object.FindObjectsOfType<Hoverbike>();
            for (int i = 0; i < bikes.Length; i++)
            {
                if (bikes[i] == null) continue;
                string uid = Plugin.UidOf(bikes[i].transform);
                UnityEngine.Vector3 previous;
                if (!start.TryGetValue(uid, out previous)) continue;
                float distance = UnityEngine.Vector3.Distance(
                    previous, bikes[i].transform.position);
                if (distance > maximum)
                {
                    maximum = distance;
                    _vehicleDriftUid = uid;
                }
            }
            return maximum;
        }

        private static string CaptureExosuitDebug()
        {
            Exosuit[] suits =
                UnityEngine.Object.FindObjectsOfType<Exosuit>();
            if (suits == null || suits.Length == 0) return "";
            Exosuit suit = suits[0];
            UniqueIdentifier ui = suit.GetComponent<UniqueIdentifier>();
            Dockable dock = suit.GetComponentInParent<Dockable>();
            Rigidbody body = suit.GetComponent<Rigidbody>();
            WorldForces[] forces =
                suit.GetComponentsInChildren<WorldForces>(true);
            int enabledForces = 0;
            for (int i = 0; i < forces.Length; i++)
                if (forces[i] != null && forces[i].enabled)
                    enabledForces++;
            UnityEngine.Vector3 local = suit.transform.localPosition;
            UnityEngine.Vector3 world = suit.transform.position;
            return "uid=" + (ui != null ? ui.Id : "")
                + ";parent=" + (suit.transform.parent != null
                    ? suit.transform.parent.name : "")
                + ";local=" + local.ToString("F3")
                + ";world=" + world.ToString("F3")
                + ";isDocked=" + (dock != null && dock.isDocked)
                + ";serializedDocked=" + (dock != null && dock.docked)
                + ";kinematic=" + (body != null && body.isKinematic)
                + ";forces=" + enabledForces + "/" + forces.Length;
        }

        private static string ReadTextIfExists(string path)
        {
            try { return File.Exists(path) ? File.ReadAllText(path) : ""; }
            catch { return ""; }
        }

        private static void DeleteIfExists(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch { }
        }

        private static string Quote(string value)
        {
            if (value == null) return "null";
            StringBuilder escaped = new StringBuilder(value.Length + 2);
            escaped.Append('"');
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': escaped.Append("\\\\"); break;
                    case '"': escaped.Append("\\\""); break;
                    case '\n': escaped.Append("\\n"); break;
                    case '\r': escaped.Append("\\r"); break;
                    case '\t': escaped.Append("\\t"); break;
                    default:
                        if (c < 32) escaped.Append("\\u").Append(((int)c).ToString("x4"));
                        else escaped.Append(c);
                        break;
                }
            }
            escaped.Append('"');
            return escaped.ToString();
        }

        private static string Env(string name, string fallback)
        {
            string value = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        private static double EnvDouble(string name, double fallback)
        {
            double value;
            return double.TryParse(Env(name, ""), NumberStyles.Float,
                CultureInfo.InvariantCulture, out value) && value >= 0 ? value : fallback;
        }
    }
}
#endif
