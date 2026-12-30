using System;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 普通房间出生流程。持久世界只在下载存档首次加载时处理。
    /// 规则（之前能用的那套）：
    ///   ① 房主有新鲜的 RESPAWN 坐标（5s 内）→ 直接用（MovePlayerToRespawnPoint）
    ///   ② 否则房主在海蛟号里 → 车旁最近安全点 / 出口
    ///   ③ 否则 → 房主现在位置旁边 1.2m
    /// </summary>
    public partial class Plugin
    {
        internal static void Diag(string s) { Log.LogInfo("BZM-SPAWN " + s); }

        private string _restoreCab;

        internal string BuiltInterior()
        {
            var cab = LocalCabin();
            if (cab == null) return null;
            string id = UidOf(cab.transform);
            return Vehicles.IsRegistered(id) ? id : null;
        }

        private Vector3? _exitBed;

        internal bool AtBuiltCabinExit(Player player, string uid)
        {
            if (string.IsNullOrEmpty(uid) || player.currentInterior != null || !player.IsUnderwater()
                || !Vehicles.IsRegistered(uid) || !UniqueIdentifier.TryGetIdentifier(uid, out var id) || id == null)
                return false;
            var cab = id.GetComponent<SeaTruckSegment>();
            return cab != null && cab.isMainCab && !cab.isDocked
                && (player.transform.position - cab.transform.position).sqrMagnitude <= 36f;
        }

        internal void RestoreBuiltInterior(WorldState.PlayerStateSnapshot state)
        {
            if (!Announced)
            {
                string uid = state.AtCabinExit ? state.RespawnInteriorUid : state.BuiltCabin;
                _exitBed = state.AtCabinExit ? new Vector3(state.RespawnX, state.RespawnY, state.RespawnZ) : (Vector3?)null;
                _restoreCab = uid;
                if (!string.IsNullOrEmpty(uid)) Log.LogInfo("BZM-VEHICLE restore interior requested");
            }
        }

        private bool WaitForBuiltInterior()
        {
            if (string.IsNullOrEmpty(_restoreCab) || _joinSpawnHost != 0 || !IsWorldCoordinator) return false;
            // Restoring where a living player stood is independent of the
            // power relay. Battery snapshots arrive after the entry barrier.
            UniqueIdentifier.TryGetIdentifier(_restoreCab, out var id);
            var cab = id != null ? id.GetComponent<SeaTruckSegment>() : null;
            var player = Player.main;
            if (cab == null || !Vehicles.IsRegistered(_restoreCab) || !cab.isMainCab || cab.isDocked)
                return Time.unscaledTime - Entry.RestoredAt < 6f;
            if (_exitBed.HasValue)
            {
                // Only use a current, clear native exit. Never teleport to a saved coordinate.
                var point = ((IInteriorSpace)cab).GetRespawnPoint();
                if (point == null || (point.GetSpawnPosition() - _exitBed.Value).sqrMagnitude > 4f
                    || !cab.FindExitPoint(out var exit, out _, SeaTruckAnimation.Animation.ExitPilot)
                    || exit.y >= Ocean.GetOceanLevel())
                    return Time.unscaledTime - Entry.RestoredAt < 6f;
                string uid = _restoreCab;
                _restoreCab = null;
                _exitBed = null;
                if (player.inSeatruckPilotingChair) return false;
                player.ExitCurrentInterior();
                player.groundMotor?.OnTeleport();
                player.groundMotor?.SetVelocity(Vector3.zero);
                player.playerController.SetControllerSize(PlayerController.ControllerSize.Swim);
                player.SetPosition(exit);
                // Personal state can arrive before the constructed cab exists.
                // Exiting into water does not call EnterInterior to bind the bed.
                WorldState.UnityPlayerStateWorld.BindRespawn(player, cab, uid);
                Diag("restored cabin exit");
                return true;
            }
            if (!cab.IsWalkable() || cab.rearConnection == null || cab.rearConnection.GetConnection() == null)
                return Time.unscaledTime - Entry.RestoredAt < 6f;
            _restoreCab = null;
            if (player.inSeatruckPilotingChair || LocalCabin() == cab) return false;
            var bed = ((IInteriorSpace)cab).GetRespawnPoint();
            if (bed == null) return false;
            player.ExitCurrentInterior();
            player.groundMotor?.OnTeleport();
            player.groundMotor?.SetVelocity(Vector3.zero);
            player.SetPosition(bed.GetSpawnPosition());
            player.EnterInterior(cab);
            Log.LogInfo("BZM-VEHICLE restored interior");
            return true;
        }

        private bool _spawnNearHost;
        private float _spawnNearHostUntil;
        private float _spawnNearHostAt;

        private int _joinSpawnHost;
        private float _joinSpawnCheckAt;
        private int _joinSpawnCorrections;
        private double _joinHoldSince;
        private int _joinHeldTicks;
        private float _joinMaxFallSpeed;
        private float _joinStableAt;

        // Intercept only this player's ground step. Never disable a controller
        // or collider that a disconnect, a scene change or a timeout must undo.
        [HarmonyLib.HarmonyPatch(typeof(PlayerController), "UpdateController")]
        private static class JoinGroundStep
        {
            [HarmonyLib.HarmonyPrefix]
            private static bool Prefix(PlayerController __instance)
            {
                Plugin plugin = _instance;
                if (plugin == null || plugin._joinSpawnHost == 0) return true;
                Player player = Player.main;
                if (player == null || player.playerController != __instance
                    || player.inSeatruckPilotingChair || !(player.currentInterior is SeaTruckSegment)
                    || !plugin.IsPersistentWorldSession || plugin._ui.SessionHostId != plugin._joinSpawnHost
                    || plugin._net == null || !plugin._net.Connected) return true;
                if (!WaitScreen.IsWaiting)
                {
                    double now = Clock.Elapsed.TotalSeconds;
                    if (plugin._joinHoldSince == 0) plugin._joinHoldSince = now;
                    if (now - plugin._joinHoldSince > 15)
                    {
                        Diag("进场保护超时，恢复原版移动");
                        plugin._joinSpawnHost = 0;
                        return true;
                    }
                    plugin._joinHeldTicks++;
                    plugin._joinMaxFallSpeed = Mathf.Max(plugin._joinMaxFallSpeed, -__instance.velocity.y);
                }
                __instance.velocity = Vector3.zero;
                player.groundMotor?.OnTeleport();
                player.groundMotor?.SetVelocity(Vector3.zero);
                return false;
            }
        }

        // Arm only on a downloaded save. A full resync, host migration or
        // reconnect in an existing scene must not teleport a live player.
        internal static void BeginWorldJoinSpawn(int host)
        {
            if (_instance == null || host == _instance.NetworkPlayerId) return;
            _instance._joinSpawnHost = host;
            _instance._joinSpawnCheckAt = 0;
            _instance._joinSpawnCorrections = 0;
            _instance._joinHoldSince = 0;
            _instance._joinHeldTicks = 0;
            _instance._joinMaxFallSpeed = 0;
            _instance._joinStableAt = 0;
        }

        private bool FinishWorldJoinSpawn(Player player)
        {
            int host = _joinSpawnHost;
            if (!_ui.IsInWorldSession || _ui.SessionHostId != host || player.inSeatruckPilotingChair)
            {
                _joinSpawnHost = 0;
                return true;
            }
            float now = Time.unscaledTime;
            float age = now - Entry.RestoredAt;
            if (now < _joinSpawnCheckAt) return false;
            _joinSpawnCheckAt = now + 0.05f;

            // RESPAWN is a hint, not a teleport coordinate. The live bed
            // belongs to a segment which may have moved since the packet.
            Vector3 reported;
            float at;
            bool valid = Respawns.TryPoint(host, out reported)
                && Respawns.TryTime(host, out at) && now - at < 5f;
            string uid;
            Respawns.TryCabin(host, out uid);
            SeaTruckSegment cab = Motion.FindTruckSegmentByUid(uid);
            RespawnPoint point = null;
            if (valid)
            {
                foreach (var segment in Motion.Segments)
                {
                    if (segment == null || !segment.isActiveAndEnabled) continue;
                    var bed = ((IInteriorSpace)segment).GetRespawnPoint();
                    if (bed == null || bed.IsInGhostBase()) continue;
                    if ((bed.GetSpawnPosition() - reported).sqrMagnitude > 4f) continue;
                    cab = RespawnPoints.SeatruckFirstSegment(segment);
                    point = bed;
                    break;
                }
                // The network sample may trail a moving train. Require both
                // the train identifier and a nearby reported spawn point.
                if (point == null && cab != null && cab.isActiveAndEnabled
                    && (cab.transform.position - reported).sqrMagnitude < 225f)
                {
                    var bed = ((IInteriorSpace)cab).GetRespawnPoint();
                    if (bed != null && !bed.IsInGhostBase()) point = bed;
                }
            }

            if (cab != null && point != null && cab.isMainCab && cab.IsValidForRespawn())
            {
                Vector3 target = point.GetSpawnPosition();
                float distance = Vector3.Distance(player.transform.position, target);
                if (LocalCabin() == cab && distance <= 2f && !player.IsUnderwater()
                    && cab.GetPlayer() == player)
                {
                    if (_joinStableAt == 0) _joinStableAt = now;
                    if (now - _joinStableAt < 0.15f) return false;
                    Diag($"进场核对通过 uid={UidOf(cab.transform)} distance={distance:F2} corrections={_joinSpawnCorrections} held={_joinHeldTicks} fallSpeed={_joinMaxFallSpeed:F2}");
                    _joinSpawnHost = 0;
                    return true;
                }
                _joinStableAt = 0;
                if (_joinSpawnCorrections < 2)
                {
                    Diag($"进场校正 uid={UidOf(cab.transform)} from={player.transform.position:F2} bed={target:F2}");
                    player.ExitCurrentInterior();
                    player.groundMotor?.OnTeleport();
                    player.groundMotor?.SetVelocity(Vector3.zero);
                    player.SetPosition(target);
                    player.EnterInterior(cab);
                    _joinSpawnCorrections++;
                    _joinSpawnCheckAt = now + 0.05f;
                    return false;
                }
            }
            if (age < 3f || (age < 8f && (!string.IsNullOrEmpty(uid) || LocalCabin() != null))) return false;
            // No verified bed. Never teleport into open water using an old
            // world coordinate. Drop a stale indoor flag only outside the train.
            var current = LocalCabin();
            if (current != null)
            {
                bool near = false;
                foreach (var segment in VehicleMotion.CollectSeatruckGroup(current))
                    if ((segment.transform.position - player.transform.position).sqrMagnitude < 36f) near = true;
                if (!near) player.ExitCurrentInterior();
            }
            Diag($"进场保留本地位置 pos={player.transform.position:F2} truck={uid} hasBed={valid} underwater={player.IsUnderwater()}");
            _joinSpawnHost = 0;
            return true;
        }

        private void TrySpawnNearHost()
        {
            if (!_spawnNearHost) return;
            if (Time.unscaledTime > _spawnNearHostUntil)
            {
                Log.LogWarning("BZM: 出生传送超时（读档超过 " + (int)(_spawnNearHostUntil - _spawnNearHostAt) + " 秒了）→ 放弃");
                _spawnNearHost = false;
                return;
            }
            if (_net == null || _ui == null || !_ui.HasActiveSession) { _spawnNearHost = false; return; }

            Player p = Player.main;
            if (p == null) return;   // 还在加载存档，等 Player.main 出来
            if (WaitScreen.IsWaiting) return;   // 还在加载/读盘 → 等加载真正结束再传
            // 读档后玩家本来就在海蛟号里（下载的是房主存档，位置一样）→ 不用再传。
            // 之前无条件传送：一旦房主那边短暂 (bed=False) 就会把你从海蛟号丢到“房主旁边”.
            int host = _ui.SessionHostId;
            if (host == 0 || host == _net.PlayerId) { _spawnNearHost = false; return; }

            // Legacy room placement needs only a fresh coordinate, never a live avatar.
            if (Positions.HostSample.Id != host || Clock.Elapsed.TotalSeconds - Positions.HostSample.Time > 3.0) return;
            PlayerPose hostPose = Positions.HostSample.Pose;

            // 下载的是房主的基础存档。新游戏或刚读档时，双方本来就在
            // 同一个出生舱/海蛟号位置附近；此时必须保留游戏自己建立的
            // currentInterior 和出生状态。无条件 SetPosition + 清 interior
            // 会把加入者从舱内/车内扔到外面，表现为出生后一直下坠。
            if ((p.transform.position - hostPose.World).sqrMagnitude <= 16f)
            {
                _spawnNearHost = false;
                if (!_spawnNearHostLogged)
                {
                    _spawnNearHostLogged = true;
                    Diag("加入者已在房主附近，保留原版出生状态 "
                        + p.transform.position.ToString("F1"));
                }
                return;
            }

            Quaternion rot = Quaternion.Euler(0f, hostPose.Yaw, 0f);
            Vector3 target = hostPose.World + rot * new Vector3(1.2f, 0f, -1.2f);

            // 优先：房主的「死亡后复活点」（Player.GetRespawnPosition：基地的床/救生舱）
            Vector3 rpPos;
            float rpAt;
            bool useRespawn = Respawns.TryPoint(host, out rpPos)
                && Respawns.TryTime(host, out rpAt)
                && Time.unscaledTime - rpAt < 5f
                && rpPos.sqrMagnitude > 0.001f;   // 只认真正的床/复活舱；没有时是剧情检查点（海面），不能用
            float _dbgAge = -1f;
            float _dbgAt;
            if (Respawns.TryTime(host, out _dbgAt)) _dbgAge = Time.unscaledTime - _dbgAt;
            Diag("出生判定 useRespawn=" + useRespawn + " age=" + _dbgAge.ToString("F1")
                + " truckIn=" + Respawns.HasCabin(host)
                + " rp=" + (useRespawn ? rpPos.ToString("F1") : "-"));

            if (useRespawn) target = rpPos;

            // 房主在海蛟号里（正在开/坐着）→ 别直接传到车里面（会卡在车里/穿模）。
            // 之前用 FindExitPoint（车尾出口，离房主有点远）→ 先试「车旁边最近的安全点」，
            // 都不行再用出口点。
            string hostTruckUid;
            if (!useRespawn && Respawns.TryCabin(host, out hostTruckUid))
            {
                SeaTruckSegment hostTruck = Motion.FindTruckSegmentByUid(hostTruckUid);
                if (hostTruck != null)
                {
                    Vector3 near;
                    if (RespawnPoints.FindSafeSpawnPointNear(hostPose.World, hostPose.Yaw, out near))
                    {
                        target = near;
                    }
                    else
                    {
                        try
                        {
                            Vector3 exit;
                            bool skip;
                            if (hostTruck.FindExitPoint(out exit, out skip)) target = exit;
                        }
                        catch { }
                    }
                }
            }

            if (useRespawn)
            {
                // 用游戏自己的复活流程：SetPosition + EnterInterior(respawnInterior)
                // → 才会把“在舱内/室内”的状态（陆地状态）设对。
                // 之前只 SetPosition + 清 currentInterior → 出生在海蛟号里却是游泳状态。
                try { p.MovePlayerToRespawnPoint(false); } catch (Exception e) { Log.LogWarning("BZM: 复活点出生失败: " + e.Message); }
                Vector3 after = p.transform.position;
                if ((after - rpPos).sqrMagnitude < 25f)   // 5m 内 → 成功（走的是房主那个复活点）
                {
                    target = after;
                    try { p.transform.rotation = rot; } catch { }
                }
                else
                {
                    Log.LogWarning("BZM: 本地复活点和房主的不一样（" + after.ToString("F1") + " vs " + rpPos.ToString("F1") + "）→ 直接用房主的位置 + 找那里的 interior");

                    // 房主复活点在海蛟号卧铺/基地里 → 必须找到那个 interior 并 EnterInterior，
                    // 否则人虽然在舱内，游戏仍按“游泳/户外”算（氧气温度不对，车一动就掉出去）
                    IInteriorSpace intr0 = RespawnPoints.FindInteriorForRespawnPoint(rpPos);
                    if (intr0 == null)
                    {
                        // 房主读档后把海蛟号开走了 → 本地这辆还在存档时的旧位置 → 坐标对不上。
                        // 用房主 TRUCK_IN 报的 uid 找本地那列，再用它自己的复活点。
                        string htUid;
                        if (Respawns.TryCabin(host, out htUid) && !string.IsNullOrEmpty(htUid) && htUid != "-")
                        {
                            SeaTruckSegment hseg = Motion.FindTruckSegmentByUid(htUid);
                            if (hseg != null)
                            {
                                SeaTruckSegment[] grp = VehicleMotion.CollectSeatruckGroup(hseg);
                                for (int gi = 0; gi < grp.Length; gi++)
                                {
                                    if (grp[gi] == null) continue;
                                    try
                                    {
                                        if (((IInteriorSpace)grp[gi]).GetRespawnPoint() != null) { intr0 = grp[gi]; break; }
                                    }
                                    catch { }
                                }
                                if (intr0 == null) intr0 = hseg;
                                Log.LogWarning("BZM: 复活点坐标对不上 → 按房主 TRUCK_IN uid 找到本地海蛟号: " + hseg.name);
                            }
                        }
                    }
                    if (intr0 != null)
                    {
                        // 海蛟号的 interior 用的是“整列最前面那节”（GetFirstSegment，进驾驶座时游戏也这么设），
                        // 不是有床的那节 → 拿 first segment 当 interior，不然状态不对（一会就掉出车）
                        IInteriorSpace intr = intr0;
                        SeaTruckSegment seg0 = intr0 as SeaTruckSegment;
                        if (seg0 != null)
                        {
                            SeaTruckSegment first = RespawnPoints.SeatruckFirstSegment(seg0);
                            if (first != null) intr = first;
                        }

                        // 落点用 intr0 的 RespawnPoint “本地现在”的坐标：
                        // 房主发来的 rpPos 可能已经 1 秒前的了 —— 车在开的话早就挪位置了
                        // → 传过去就是车后面的一片水 → 掉下去摔死。
                        Vector3 put = rpPos;
                        try
                        {
                            RespawnPoint rpNow = intr0.GetRespawnPoint();
                            if (rpNow != null) put = rpNow.GetSpawnPosition();
                        }
                        catch { }
                        p.SetPosition(put, rot);

                        try { p.EnterInterior(intr); } catch (Exception e) { Log.LogWarning("BZM: EnterInterior 失败: " + e.Message); }
                        Log.LogInfo("BZM: 房主复活点 → interior: " + ((MonoBehaviour)intr).name + " @ " + put.ToString("F1"));
                        target = put;
                    }
                    else
                    {
                        Log.LogWarning("BZM: 房主复活点附近找不到任何 interior");
                        p.SetPosition(rpPos, rot);
                        try { if (p.currentInterior != null) p.currentInterior = null; } catch { }
                        try { p.SetCurrentSub(null); } catch { }
                        target = rpPos;
                    }
                }
            }
            else
            {
                p.SetPosition(target, rot);

                // 读档可能把“玩家在某个 interior 里”的状态带过来 → 人挪出来了但状态还在 →
                // 走路像在陆地上、不能动。清掉（currentInterior 的 setter 会 SetPlayerInsideState(false)）
                try
                {
                    if (p.currentInterior != null) p.currentInterior = null;
                }
                catch { }
                try { p.SetCurrentSub(null); } catch { }
            }

            // 一次就够（等 WaitScreen 结束才传）——之前每帧都传 + 每次都把截止时间 +4 秒
            // → 永远停不下来，人就被钉在房主旁边动不了
            _spawnNearHost = false;
            if (!_spawnNearHostLogged)
            {
                _spawnNearHostLogged = true;
                Diag("队友出生 → 传送到" + (useRespawn ? "房主复活点" : "房主旁边") + " "
                    + target.ToString("F1") + " (host=" + host
                    + " interior=" + (p.currentInterior != null ? "set" : "null") + ")");
            }
        }

        internal void BeginRoomJoin()
        {
            // 我是加入的一方 → 等存档加载完把玩家放到房主旁边（不再是存档里那个老出生点）
            _spawnNearHost = true;
            _spawnNearHostLogged = false;
            _spawnNearHostAt = Time.unscaledTime;
            _spawnNearHostUntil = Time.unscaledTime + 900f;   // 读档可能要几分钟，180 太短了
        }

    }
}
