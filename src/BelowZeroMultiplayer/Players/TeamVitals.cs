using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class TeamVitals
    {
        private readonly Plugin _host;

        internal TeamVitals(Plugin host)
        {
            _host = host;
        }

        internal void UpdateRemoteVitalsHuds()
        {
            if (_host.Peers.Active.Count == 0) return;
            foreach (KeyValuePair<int, RemotePlayers.RemotePlayer> kv in _host.Peers.Active)
            {
                RemotePlayers.RemotePlayer rp = kv.Value;
                if (rp == null || rp.Vitals == null) continue;
                PlayerVitals v;
                if (_remoteVitals.TryGetValue(kv.Key, out v) && Time.unscaledTime - v.At <= 5f)
                {
                    rp.Vitals.SetValues(v.Health, v.MaxHealth, v.Oxygen, v.MaxOxygen, v.Food, v.Water);
                }
            }
        }

        private sealed class PlayerVitals
        {
            public float Health, MaxHealth, Food, Water, Oxygen, MaxOxygen, Temp, MaxTemp;
            public float At;
        }
        private readonly Dictionary<int, PlayerVitals> _remoteVitals = new Dictionary<int, PlayerVitals>();
        private float _vitalsSendAt;

        internal void PollPlayerVitals()
        {
            if (_host.Connection == null || _host.Connection.PlayerId == 0) return;
            if (Time.unscaledTime < _vitalsSendAt) return;
            _vitalsSendAt = Time.unscaledTime + 1f;

            Player p = Player.main;
            if (p == null || p.liveMixin == null || p.oxygenMgr == null) return;
            Survival sv = p.GetComponent<Survival>();
            float food = sv != null ? sv.food : 0f;
            float water = sv != null ? sv.water : 0f;
            BodyTemperature bt = p.GetComponent<BodyTemperature>();
            float heat = bt != null ? bt.currentBodyHeatValue : 0f;
            float maxHeat = bt != null ? bt.maxBodyHeatValue : 100f;
            _host.Connection.Send("PSTAT",
                p.liveMixin.health.ToString("F1", CultureInfo.InvariantCulture),
                p.liveMixin.maxHealth.ToString("F1", CultureInfo.InvariantCulture),
                food.ToString("F1", CultureInfo.InvariantCulture),
                water.ToString("F1", CultureInfo.InvariantCulture),
                p.oxygenMgr.GetOxygenAvailable().ToString("F1", CultureInfo.InvariantCulture),
                p.oxygenMgr.GetOxygenCapacity().ToString("F1", CultureInfo.InvariantCulture),
                heat.ToString("F1", CultureInfo.InvariantCulture),
                maxHeat.ToString("F1", CultureInfo.InvariantCulture));
        }

        internal void OnPStat(NetMessage msg)
        {
            if (msg.Args.Length < 9) return;
            int id = msg.IntArg(0);
            if (_host.Connection != null && id == _host.Connection.PlayerId) return;
            PlayerVitals v = new PlayerVitals
            {
                Health = Plugin.ParseFloat(msg.Arg(1)),
                MaxHealth = Plugin.ParseFloat(msg.Arg(2)),
                Food = Plugin.ParseFloat(msg.Arg(3)),
                Water = Plugin.ParseFloat(msg.Arg(4)),
                Oxygen = Plugin.ParseFloat(msg.Arg(5)),
                MaxOxygen = Plugin.ParseFloat(msg.Arg(6)),
                Temp = Plugin.ParseFloat(msg.Arg(7)),
                MaxTemp = Plugin.ParseFloat(msg.Arg(8)),
                At = Time.unscaledTime
            };
            _remoteVitals[id] = v;
            if (_host.Lobby != null) _host.Lobby.MarkRoomPageDirty();
        }

        /// <summary>左上角队伍面板用的数据：自己在最前，然后是有 PSTAT 的远程玩家。</summary>
        internal List<Plugin.VitalsEntry> GetVitalsEntries()
        {
            List<Plugin.VitalsEntry> list = new List<Plugin.VitalsEntry>();
            if (_host.Lobby == null || !_host.Lobby.HasActiveSession) return list;
            if (Player.main == null) return list;

            int my = _host.Connection != null ? _host.Connection.PlayerId : 0;
            if (my != 0)
            {
                Player p = Player.main;
                Survival sv = p.GetComponent<Survival>();
                BodyTemperature bt = p.GetComponent<BodyTemperature>();
                Plugin.VitalsEntry e = new Plugin.VitalsEntry();
                e.Id = my;
                e.Name = _host.NetworkPlayerName ?? "Me";
                if (p.liveMixin != null) { e.Health = p.liveMixin.health; e.MaxHealth = p.liveMixin.maxHealth; }
                if (p.oxygenMgr != null) { e.Oxygen = p.oxygenMgr.GetOxygenAvailable(); e.MaxOxygen = p.oxygenMgr.GetOxygenCapacity(); }
                e.Food = sv != null ? sv.food : 0f;
                e.Water = sv != null ? sv.water : 0f;
                e.Temp = bt != null ? bt.currentBodyHeatValue : 0f;
                e.MaxTemp = bt != null ? bt.maxBodyHeatValue : 100f;
                list.Add(e);
            }

            foreach (KeyValuePair<int, PlayerVitals> kv in _remoteVitals)
            {
                PlayerVitals v = kv.Value;
                if (Time.unscaledTime - v.At > 5f) continue;
                Plugin.VitalsEntry e = new Plugin.VitalsEntry();
                e.Id = kv.Key;
                string nm = _host.Lobby.GetMemberName(kv.Key);
                e.Name = string.IsNullOrEmpty(nm) ? ("#" + kv.Key) : nm;
                e.Health = v.Health; e.MaxHealth = v.MaxHealth;
                e.Food = v.Food; e.Water = v.Water;
                e.Oxygen = v.Oxygen; e.MaxOxygen = v.MaxOxygen;
                e.Temp = v.Temp; e.MaxTemp = v.MaxTemp;
                list.Add(e);
            }
            return list;
        }

        internal void ResetScene() => _remoteVitals.Clear();
    }
}
