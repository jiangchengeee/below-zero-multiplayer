using System;
using System.Collections.Generic;
using System.Globalization;
using BelowZeroMultiplayer.WorldState;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class VehicleState
    {
        private readonly Plugin _host;

        internal VehicleState(Plugin host)
        {
            _host = host;
        }

        private float _vehHealthSendAt;
        private float _vehDiagAt;

        /// <summary>把自己正在开的载具的耐久（LiveMixin health 比例）每秒发一次。</summary>
        internal void SendVehicleHealth()
        {
            if (_host.Connection == null || _host.Connection.PlayerId == 0) return;
            if (Time.unscaledTime < _vehHealthSendAt) return;
            _vehHealthSendAt = Time.unscaledTime + 1f;

            foreach (string uid in _host.Motion.Piloted)
            {
                if (!_host.Session.Ownership.CanPublishVehicleEntity(uid))
                    continue;
                UniqueIdentifier ui;
                if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) continue;
                LiveMixin lm = ui.GetComponent<LiveMixin>();
                if (lm == null) lm = ui.GetComponentInParent<LiveMixin>();
                if (lm == null) continue;
                float f = lm.maxHealth > 0.01f ? Mathf.Clamp01(lm.health / lm.maxHealth) : 1f;
                float pf = -1f;
                try
                {
                    Exosuit exo = ui.GetComponent<Exosuit>();
                    Hoverbike hb = ui.GetComponent<Hoverbike>();
                    SeaTruckSegment sg = ui.GetComponent<SeaTruckSegment>();
                    if (exo != null) { float h1, p1, t1; exo.GetHUDValues(out h1, out p1, out t1); pf = p1; }
                    else if (hb != null) { float h2, p2; hb.GetHUDValues(out h2, out p2); pf = p2; }
                    else if (sg != null)
                    {
                        _host.Session.Energy?.SampleCab(sg, uid);
                        PowerRelay rel = (sg.motor != null && sg.motor.relay != null) ? sg.motor.relay : sg.relay;
                        if (rel != null) { float mx = rel.GetMaxPower(); pf = mx > 0.001f ? rel.GetPower() / mx : 0f; }
                    }
                    if (Time.unscaledTime >= _vehDiagAt)
                    {
                        _vehDiagAt = Time.unscaledTime + 3f;
                        Plugin.Log.LogInfo("BZM-VEH 发 uid=" + uid + " h=" + f.ToString("F2") + " pf=" + pf.ToString("F2")
                            + " exo=" + (exo != null) + " hb=" + (hb != null) + " sg=" + (sg != null)
                            + " relay=" + (sg != null && sg.relay != null)
                            + " motorRelay=" + (sg != null && sg.motor != null && sg.motor.relay != null));
                    }
                }
                catch { }
                _host.Connection.Send("VEHH", uid, f.ToString("F3", CultureInfo.InvariantCulture), pf.ToString("F3", CultureInfo.InvariantCulture));
            }
        }

        internal void OnVehHealth(NetMessage msg)
        {
            if (msg.Args.Length < 3) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            string uid = msg.Arg(1);
            if (_host.Motion.IsPiloting(uid)) return;   // 我自己在开的这辆，以本地为准
            float f = Plugin.ParseFloat(msg.Arg(2));
            UniqueIdentifier ui;
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return;
            LiveMixin lm = ui.GetComponent<LiveMixin>();
            if (lm == null) lm = ui.GetComponentInParent<LiveMixin>();
            if (lm == null) return;
            lm.health = Mathf.Clamp01(f) * lm.maxHealth;

            if (msg.Args.Length >= 4)
            {
                float pf = Plugin.ParseFloat(msg.Arg(3));
                // The owned SeaTruck sends individual cells. A rounded,
                // delayed relay total must not overwrite those same batteries.
                SeaTruckSegment cab = ui.GetComponent<SeaTruckSegment>();
                if (pf >= 0f && !(_host.IsPersistentWorldSession && cab != null && cab.isMainCab))
                    ApplyVehiclePower(ui, pf);
            }
        }

        /// <summary>把电量比例写回载具（海蛟号用 relay；海虾号/雪狐号用能量接口）。</summary>
        private void ApplyVehiclePower(UniqueIdentifier ui, float frac)
        {
            try
            {
                float f = Mathf.Clamp01(frac);

                // 海蛟号要先判：它身上还挂着别的 EnergyInterface（车厢模块的），
                // 之前先走 EnergyInterface 分支 → 写的是错的对象 → HUD 还是 100。
                SeaTruckSegment sg = ui.GetComponent<SeaTruckSegment>();
                if (sg != null)
                {
                    PowerRelay rel = (sg.motor != null && sg.motor.relay != null) ? sg.motor.relay : sg.relay;
                    if (rel != null)
                    {
                        float mx = rel.GetMaxPower();
                        float cur = rel.GetPower();
                        float d = f * mx - cur;
                        if (mx > 0.001f && Mathf.Abs(d) > 0.5f)
                        {
                            float modified;
                            rel.ModifyPower(d, out modified);
                        }
                        Plugin.Log.LogInfo("BZM-VEH 写回 海蛟号 f=" + f.ToString("F2") + " cur=" + cur.ToString("F1") + "/" + mx.ToString("F1") + " d=" + d.ToString("F1"));
                    }
                    return;
                }

                Hoverbike hb = ui.GetComponent<Hoverbike>();
                if (hb != null && hb.energyMixin != null)
                {
                    float cur0 = hb.energyMixin.charge;
                    hb.energyMixin.ModifyCharge(f * hb.energyMixin.capacity - cur0);
                    Plugin.Log.LogInfo("BZM-VEH 写回 雪狐号 " + f.ToString("F2"));
                    return;
                }

                EnergyInterface ei = ui.GetComponent<EnergyInterface>();
                if (ei == null) ei = ui.GetComponentInChildren<EnergyInterface>(true);
                if (ei != null)
                {
                    float charge, cap;
                    ei.GetValues(out charge, out cap);
                    float target = f * cap;
                    if (target > charge) ei.AddEnergy(target - charge);
                    else if (target < charge) ei.ConsumeEnergy(charge - target);
                    Plugin.Log.LogInfo("BZM-VEH 写回 能量接口 " + f.ToString("F2"));
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning("BZM: 写回电量失败: " + e.Message); }
        }

        internal bool ApplyDurableVehicleState(
            string uid, IDictionary<string, string> fields)
        {
            UniqueIdentifier ui;
            if (string.IsNullOrEmpty(uid) || fields == null) return false;
            _host.Vehicles.Restore(uid, fields);
            if (!UniqueIdentifier.TryGetIdentifier(uid, out ui) || ui == null) return false;
            bool localPilot = _host.Motion.IsPiloting(uid);
            string raw;
            bool dockingPending = false;
            Dockable ownedDockable = VehicleDocking.FindOwned(ui);
            bool dockedState = ownedDockable != null && ownedDockable.isDocked;
            if (!localPilot && fields.TryGetValue("health", out raw))
            {
                float fraction;
                if (float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
                {
                    LiveMixin live = ui.GetComponent<LiveMixin>();
                    if (live == null) live = ui.GetComponentInParent<LiveMixin>();
                    if (live != null && live.maxHealth > 0f)
                        live.health = Mathf.Clamp01(fraction) * live.maxHealth;
                }
            }
            if (!localPilot && fields.TryGetValue("power", out raw))
            {
                float fraction;
                if (float.TryParse(raw, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out fraction))
                    ApplyVehiclePower(ui, Mathf.Clamp01(fraction));
            }
            if (fields.TryGetValue("docked", out raw))
            {
                Dockable dockable = ownedDockable;
                if (dockable == null)
                {
                    dockingPending = raw == "1";
                    dockedState = raw == "1";
                }
                else
                {
                    bool desired = raw == "1";
                    dockedState = desired;
#if BZM_E2E
                    if (ui.GetComponent<Exosuit>() != null && dockable.isDocked != desired)
                        Plugin.Log.LogInfo($"BZM-E2E suit dock {dockable.isDocked} -> {desired} ready={_host.IsWorldGameplayReady}");
#endif
                    if (dockable.isDocked != desired)
                    {
                        try
                        {
                            IDockingBay bay = null;
                            string bayUid = "";
                            if (desired
                                && fields.TryGetValue("dock_bay", out bayUid))
                                bay = VehicleDocking.FindBay(bayUid);
                            string typeValue;
                            int typeNumber = desired ? 1 : 0;
                            if (fields.TryGetValue("dock_type", out typeValue))
                                int.TryParse(
                                    typeValue, NumberStyles.Integer,
                                    CultureInfo.InvariantCulture, out typeNumber);
                            if (desired)
                                dockingPending = !VehicleDocking.Attach(dockable, bay, typeNumber);
                            else VehicleDocking.Release(dockable);
                        }
                        catch (Exception e)
                        {
                            Exception root = e.InnerException ?? e;
                            Plugin.Log.LogWarning("BZM-VEH 写回 docking 失败 " + uid
                                + ": " + root.Message);
                            dockingPending = true;
                        }
                    }
                }
            }
            bool remoteDriving = _host.Motion.HasRecentDriver(uid);
            if (!localPilot && !remoteDriving
                && !dockedState
                && fields.ContainsKey("x") && fields.ContainsKey("y")
                && fields.ContainsKey("z") && fields.ContainsKey("qx")
                && fields.ContainsKey("qy") && fields.ContainsKey("qz")
                && fields.ContainsKey("qw"))
            {
                float x, y, z, qx, qy, qz, qw;
                if (float.TryParse(fields["x"], NumberStyles.Float, CultureInfo.InvariantCulture, out x)
                    && float.TryParse(fields["y"], NumberStyles.Float, CultureInfo.InvariantCulture, out y)
                    && float.TryParse(fields["z"], NumberStyles.Float, CultureInfo.InvariantCulture, out z)
                    && float.TryParse(fields["qx"], NumberStyles.Float, CultureInfo.InvariantCulture, out qx)
                    && float.TryParse(fields["qy"], NumberStyles.Float, CultureInfo.InvariantCulture, out qy)
                    && float.TryParse(fields["qz"], NumberStyles.Float, CultureInfo.InvariantCulture, out qz)
                    && float.TryParse(fields["qw"], NumberStyles.Float, CultureInfo.InvariantCulture, out qw))
                {
                    Plugin.ApplyNetworkPose(ui.transform, new Vector3(x, y, z), new Quaternion(qx, qy, qz, qw));
                }
            }
            return !dockingPending;
        }
    }
}
