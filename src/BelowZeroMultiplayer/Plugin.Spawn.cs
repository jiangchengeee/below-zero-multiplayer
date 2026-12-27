using System;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    /// <summary>
    /// 出生流程（状态机，唯一入口：Plugin.Update → TrySpawnNearHost()）
    /// 规则（之前能用的那套）：
    ///   ① 房主有新鲜的 RESPAWN 坐标（5s 内）→ 直接用（MovePlayerToRespawnPoint）
    ///   ② 否则房主在海蛟号里 → 车旁最近安全点 / 出口
    ///   ③ 否则 → 房主现在位置旁边 1.2m
    /// </summary>
    public partial class Plugin
    {
        internal static void Diag(string s) { Log.LogInfo("BZM-SPAWN " + s); }

        private bool _spawnNearHost;
        private float _spawnNearHostUntil;
        private float _spawnNearHostAt;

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

            RemotePlayer rp;
            if (!_remotePlayers.TryGetValue(host, out rp) || rp == null || rp.Snapshots.Count == 0) return;
            Snapshot s = rp.Snapshots[rp.Snapshots.Count - 1];
            if (Clock.Elapsed.TotalSeconds - s.Time > 3.0) return;   // 房主的位置太旧了，等下一个包

            // 下载的是房主的基础存档。新游戏或刚读档时，双方本来就在
            // 同一个出生舱/海蛟号位置附近；此时必须保留游戏自己建立的
            // currentInterior 和出生状态。无条件 SetPosition + 清 interior
            // 会把加入者从舱内/车内扔到外面，表现为出生后一直下坠。
            if ((p.transform.position - s.Pos).sqrMagnitude <= 16f)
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

            Quaternion rot = Quaternion.Euler(0f, s.Yaw, 0f);
            Vector3 target = s.Pos + rot * new Vector3(1.2f, 0f, -1.2f);

            // 优先：房主的「死亡后复活点」（Player.GetRespawnPosition：基地的床/救生舱）
            Vector3 rpPos;
            float rpAt;
            bool useRespawn = _remoteRespawn.TryGetValue(host, out rpPos)
                && _remoteRespawnAt.TryGetValue(host, out rpAt)
                && Time.unscaledTime - rpAt < 5f
                && rpPos.sqrMagnitude > 0.001f;   // 只认真正的床/复活舱；没有时是剧情检查点（海面），不能用
            float _dbgAge = -1f;
            float _dbgAt;
            if (_remoteRespawnAt.TryGetValue(host, out _dbgAt)) _dbgAge = Time.unscaledTime - _dbgAt;
            Diag("出生判定 useRespawn=" + useRespawn + " age=" + _dbgAge.ToString("F1")
                + " truckIn=" + _remoteTruckIn.ContainsKey(host)
                + " rp=" + (useRespawn ? rpPos.ToString("F1") : "-"));

            if (useRespawn) target = rpPos;

            // 房主在海蛟号里（正在开/坐着）→ 别直接传到车里面（会卡在车里/穿模）。
            // 之前用 FindExitPoint（车尾出口，离房主有点远）→ 先试「车旁边最近的安全点」，
            // 都不行再用出口点。
            string hostTruckUid;
            if (!useRespawn && _remoteTruckIn.TryGetValue(host, out hostTruckUid))
            {
                SeaTruckSegment hostTruck = FindTruckSegmentByUid(hostTruckUid);
                if (hostTruck != null)
                {
                    Vector3 near;
                    if (FindSafeSpawnPointNear(s.Pos, s.Yaw, out near))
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
                    IInteriorSpace intr0 = FindInteriorForRespawnPoint(rpPos);
                    if (intr0 == null)
                    {
                        // 房主读档后把海蛟号开走了 → 本地这辆还在存档时的旧位置 → 坐标对不上。
                        // 用房主 TRUCK_IN 报的 uid 找本地那列，再用它自己的复活点。
                        string htUid;
                        if (_remoteTruckIn.TryGetValue(host, out htUid) && !string.IsNullOrEmpty(htUid) && htUid != "-")
                        {
                            SeaTruckSegment hseg = FindTruckSegmentByUid(htUid);
                            if (hseg != null)
                            {
                                SeaTruckSegment[] grp = CollectSeatruckGroup(hseg);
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
                            SeaTruckSegment first = SeatruckFirstSegment(seg0);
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

    }
}
