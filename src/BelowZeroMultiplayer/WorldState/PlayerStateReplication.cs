using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace BelowZeroMultiplayer.WorldState
{
    /// <summary>
    /// Per-identity private state. The server stores and restores this only to
    /// the same persistent identity; it is never globally replicated.
    /// </summary>
    internal sealed class PlayerStateReplication
    {
        private readonly Plugin _plugin;
        private readonly UnityPlayerStateWorld _world;
        private string _lastPayload = "";
        private bool _receivedRestore;
        private bool _initialized;
        private float _timer;

        public PlayerStateReplication(Plugin plugin)
        {
            _plugin = plugin;
            _world = new UnityPlayerStateWorld(plugin);
        }

        public void ResetSession()
        {
            _lastPayload = "";
            _receivedRestore = false;
            _initialized = false;
            _timer = 0f;
        }

        public void OnWorldRestoreComplete()
        {
            if (_initialized) return;
            if (_receivedRestore)
            {
                _initialized = true;
                return;
            }
            _world.RekeyPersonalItems(_plugin.NetworkPlayerIdentity);
            string payload = Encode(_world.Capture());
            _lastPayload = payload;
            _initialized = true;
            Send(payload);
        }

        public void Update()
        {
            if (!_plugin.IsPersistentWorldSession || !_plugin.IsWorldRestoreReady
                || !_initialized || _world.IsApplying
                || _plugin.HasPendingLeaseMutationsForPlayerState)
                return;
            _timer += UnityEngine.Time.unscaledDeltaTime;
            if (_timer < 2f) return;
            _timer = 0f;
            string payload = Encode(_world.Capture());
            if (payload != _lastPayload)
            {
                _lastPayload = payload;
                Send(payload);
            }
        }

        public bool HandleNetworkMessage(NetMessage msg)
        {
            if (msg.Type != "WORLD_RESTORE_PLAYER_STATE" || msg.Args == null
                || msg.Args.Length < 3) return false;
            _receivedRestore = true;
            if (msg.Arg(2) != "1")
            {
                _receivedRestore = false;
                OnWorldRestoreComplete();
                return true;
            }
            if (msg.Args.Length < 4) return true;
            byte[] raw;
            try
            {
                raw = DecodeB64(msg.Arg(3));
            }
            catch
            {
                return true;
            }
            PlayerStateSnapshot snapshot = DecodeSnapshot(Encoding.UTF8.GetString(raw));
            if (snapshot == null) return true;
            _world.Apply(snapshot);
            _lastPayload = msg.Arg(3);
            _initialized = true;
            return true;
        }

#if BZM_E2E
        public string CaptureDebug()
        {
            return Encode(_world.Capture());
        }

        internal string DebugSetOxygen(float fraction)
        {
            _lastPayload = "";
            _timer = 0f;
            return _world.SetOxygenFractionForTest(fraction);
        }
#endif

        private void Send(string payload)
        {
            if (!_plugin.IsPersistentWorldSession || string.IsNullOrEmpty(payload))
                return;
            _plugin.SendWorldState("PLAYER_STATE", payload);
        }

        private static string Encode(PlayerStateSnapshot snapshot)
        {
            StringBuilder text = new StringBuilder();
            text.Append("1\n");
            for (int i = 0; i < snapshot.Inventory.Count; i++)
            {
                PlayerItemState item = snapshot.Inventory[i];
                text.Append("INV\t").Append(item.Uid).Append('\t')
                    .Append(item.TechType.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }
            for (int i = 0; i < snapshot.Equipment.Count; i++)
            {
                PlayerItemState item = snapshot.Equipment[i];
                text.Append("EQUIP\t").Append(item.Uid).Append('\t')
                    .Append(item.TechType.ToString(CultureInfo.InvariantCulture))
                    .Append('\t').Append(item.Slot).Append('\n');
            }
            List<int> slots = new List<int>(snapshot.QuickSlots.Keys);
            slots.Sort();
            for (int i = 0; i < slots.Count; i++)
            {
                text.Append("QUICK\t")
                    .Append(slots[i].ToString(CultureInfo.InvariantCulture))
                    .Append('\t').Append(snapshot.QuickSlots[slots[i]]).Append('\n');
            }
            text.Append("VITALS\t").Append(F(snapshot.HealthFraction))
                .Append('\t').Append(F(snapshot.Food))
                .Append('\t').Append(F(snapshot.Water))
                .Append('\t').Append(F(snapshot.Heat))
                .Append('\t').Append(F(snapshot.MaxHeat)).Append('\n');
            text.Append("OXYGEN\t").Append(F(snapshot.OxygenAvailable))
                .Append('\t').Append(F(snapshot.OxygenCapacity)).Append('\n');
            if (snapshot.RespawnPresent)
            {
                text.Append("RESPAWN\t").Append(F(snapshot.RespawnX))
                    .Append('\t').Append(F(snapshot.RespawnY))
                    .Append('\t').Append(F(snapshot.RespawnZ))
                    .Append("\t1\t").Append(snapshot.RespawnInteriorUid ?? "")
                    .Append('\n');
            }
            return B64(Encoding.UTF8.GetBytes(text.ToString()));
        }

        private static PlayerStateSnapshot DecodeSnapshot(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            string[] lines = text.Split('\n');
            if (lines.Length < 2 || lines[0] != "1") return null;
            PlayerStateSnapshot snapshot = new PlayerStateSnapshot();
            try
            {
                for (int i = 1; i < lines.Length; i++)
                {
                    if (lines[i].Length == 0) continue;
                    string[] part = lines[i].Split('\t');
                    switch (part[0])
                    {
                        case "INV":
                            if (part.Length != 3) return null;
                            snapshot.Inventory.Add(new PlayerItemState
                            {
                                Uid = part[1],
                                TechType = int.Parse(part[2], CultureInfo.InvariantCulture),
                            });
                            break;
                        case "EQUIP":
                            if (part.Length != 4) return null;
                            snapshot.Equipment.Add(new PlayerItemState
                            {
                                Uid = part[1],
                                TechType = int.Parse(part[2], CultureInfo.InvariantCulture),
                                Slot = part[3],
                            });
                            break;
                        case "QUICK":
                            if (part.Length != 3) return null;
                            snapshot.QuickSlots[int.Parse(
                                part[1], CultureInfo.InvariantCulture)] = part[2];
                            break;
                        case "VITALS":
                            if (part.Length != 6) return null;
                            snapshot.HealthFraction = ParseF(part[1]);
                            snapshot.Food = ParseF(part[2]);
                            snapshot.Water = ParseF(part[3]);
                            snapshot.Heat = ParseF(part[4]);
                            snapshot.MaxHeat = ParseF(part[5]);
                            break;
                        case "OXYGEN":
                            if (part.Length != 3) return null;
                            snapshot.OxygenAvailable = ParseF(part[1]);
                            snapshot.OxygenCapacity = ParseF(part[2]);
                            break;
                        case "RESPAWN":
                            if (part.Length != 6) return null;
                            snapshot.RespawnX = ParseF(part[1]);
                            snapshot.RespawnY = ParseF(part[2]);
                            snapshot.RespawnZ = ParseF(part[3]);
                            snapshot.RespawnPresent = part[4] == "1";
                            snapshot.RespawnInteriorUid = part[5] ?? "";
                            break;
                        default:
                            return null;
                    }
                }
                return snapshot;
            }
            catch
            {
                return null;
            }
        }

        private static float ParseF(string value)
        {
            return float.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private static string F(float value)
        {
            return value.ToString("R", CultureInfo.InvariantCulture);
        }

        private static string B64(byte[] bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=')
                .Replace('+', '-').Replace('/', '_');
        }

        private static byte[] DecodeB64(string value)
        {
            string standard = value.Replace('-', '+').Replace('_', '/');
            standard += new string('=', (4 - standard.Length % 4) % 4);
            return Convert.FromBase64String(standard);
        }
    }
}
