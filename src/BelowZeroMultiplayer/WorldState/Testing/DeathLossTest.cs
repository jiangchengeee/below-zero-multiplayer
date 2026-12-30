#if BZM_E2E
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        private readonly List<string> _lossCandidates = new List<string>();
        private bool _deathStarted, _deathReturned;
        private string _deathFailure;

        private IEnumerator ExerciseDeath(string dir)
        {
            if (GameModeManager.GetOption<bool>(GameOption.PermanentDeath))
            {
                _deathFailure = "permanent death is not a test fixture";
                yield break;
            }
            for (int i = 0; i < 2; i++)
            {
                var request = new TaskResult<GameObject>();
                yield return CraftData.InstantiateFromPrefabAsync(TechType.Titanium, request, false);
                var root = request.Get();
                var item = root.GetComponent<Pickupable>();
                if (!Inventory.main.Pickup(item, true))
                {
                    Destroy(root);
                    _deathFailure = "no inventory space";
                    yield break;
                }
                item.destroyOnDeath = true;
                _lossCandidates.Add(WorldItems.ItemUid(item));
            }
            yield return new WaitForSeconds(3);
            if (LocalCabin()!=null || !Player.main.IsUnderwater())
            {
                _deathFailure = "expected underwater death";
                yield break;
            }
            Player.main.liveMixin.Kill();
            if (Player.main.liveMixin.IsAlive()) { _deathFailure = "kill did not run"; yield break; }
            yield return new WaitForSeconds(7);
            while (!Player.main.liveMixin.IsAlive() || !Player.main.playerController.inputEnabled)
                yield return null;
            foreach (InventoryItem entry in Inventory.main.container)
                _lossCandidates.Remove(WorldItems.ItemUid(entry.item));
            if (_lossCandidates.Count==0) { _deathFailure = "no native loss"; yield break; }
            File.WriteAllLines(Path.Combine(dir,"loss.tmp"),_lossCandidates);
            File.Move(Path.Combine(dir,"loss.tmp"),Path.Combine(dir,"loss.txt"));
            _deathReturned=true;
        }

        private bool _handoffDropStarted, _handoffLeaseRequested;

        private IEnumerator CreateHandoffDrop(string dir)
        {
            var task = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(TechType.Titanium, task, false);
            var item = task.Get().GetComponent<Pickupable>();
            item.transform.position = Player.main.transform.position + Vector3.up;
            Items.NotifyLocalItemDropped(item);
            File.WriteAllText(Path.Combine(dir, "loss.tmp"), WorldItems.ItemUid(item));
            File.Move(Path.Combine(dir, "loss.tmp"), Path.Combine(dir, "loss.txt"));
        }

        internal bool AttemptHandoffPickupForTest(string dir, string role)
        {
            if (!_handoffDropStarted && role == "host")
            {
                _handoffDropStarted = true;
                StartCoroutine(CreateHandoffDrop(dir));
            }
            if (_raceTime == 0 && (!VerifyLoss(dir, role)
                || !File.Exists(Path.Combine(dir, "loss-host.txt"))
                || !File.Exists(Path.Combine(dir, "loss-guest.txt"))
                || (File.Exists(Path.Combine(dir, "third-picker"))
                    && !File.Exists(Path.Combine(dir, "loss-member2.txt"))))) return false;
            if (role == "guest" && !_handoffLeaseRequested
                && File.ReadAllText(Path.Combine(dir, "handoff-loot")) == "guest-lease")
            {
                // Keep both local predictions simultaneous. The queued guest
                // pickup proceeds normally once the test hold expires.
                _handoffLeaseRequested = true;
                string uid = File.ReadAllText(Path.Combine(dir, "loss.txt"));
                Session.Leases.HoldForTest("worlditem:" + uid, 1800);
            }
            RacePickup(dir, role);
            if (!_attemptedPickup) return false;
            File.WriteAllText(Path.Combine(dir, "attempt-" + role + ".txt"), "1");
            return true;
        }

        internal void CheckHandoffPickupForTest(string dir, string role)
        {
            string uid = File.ReadAllLines(Path.Combine(dir, "loss.txt"))[0];
            RecordPickup(dir, role, uid);
        }

        private long _raceTime;
        private bool _attemptedPickup;
        private bool RacePickup(string dir, string role)
        {
            string uid = File.ReadAllLines(Path.Combine(dir,"loss.txt"))[0];
            if (role!="reopen")
            {
                string barrier = Path.Combine(dir, "pickup-at.txt");
                if (_raceTime==0)
                {
                    if (role=="host") File.WriteAllText(barrier,DateTime.UtcNow.AddSeconds(1).Ticks.ToString());
                    if (!File.Exists(barrier) || !long.TryParse(File.ReadAllText(barrier),out _raceTime)) return false;
                }
                if (DateTime.UtcNow.Ticks<_raceTime) return false;
                if (!_attemptedPickup)
                {
                    _attemptedPickup=true;
                    var item=WorldItems.FindPickupableByUid(uid);
                    if (item==null || !item.gameObject.activeInHierarchy)
                        throw new Exception("pickup race missed");
                    if (!Inventory.main.Pickup(item,true)) throw new Exception("pickup rejected locally");
                }
                if (DateTime.UtcNow.Ticks-_raceTime<TimeSpan.TicksPerSecond*7) return false;
            }
            return RecordPickup(dir, role, uid);
        }

        private bool RecordPickup(string dir, string role, string uid)
        {
            int count=0;
            foreach (InventoryItem entry in Inventory.main.container)
                if (WorldItems.ItemUid(entry.item)==uid) count++;
            foreach(var item in FindObjectsOfType<Pickupable>())
                if (WorldItems.ItemUid(item)==uid && item.gameObject.activeInHierarchy)
                    throw new Exception("loot still on ground");
            if (count>1) throw new Exception("loot duplicated");
            File.WriteAllText(Path.Combine(dir,"pickup-"+role+".txt"),count.ToString());
            return true;
        }

        private bool VerifyLoss(string dir,string role)
        {
            string path=Path.Combine(dir,"loss.txt");
            if (!File.Exists(path)) return false;
            string[] ids=File.ReadAllLines(path);
            var objects=FindObjectsOfType<Pickupable>();
            foreach (var uid in ids)
            {
                int count=0;
                foreach(var item in objects)
                    if (item.gameObject.activeInHierarchy && item.GetTechType()==TechType.Titanium && WorldItems.ItemUid(item)==uid) count++;
                if (count>1) throw new Exception("duplicated drop");
                if (count==0) return false;
                foreach (InventoryItem entry in Inventory.main.container)
                    if (WorldItems.ItemUid(entry.item)==uid) throw new Exception("drop retained in inventory");
            }
            File.WriteAllText(Path.Combine(dir,"loss-"+role+".txt"),"unique="+ids.Length);
            return true;
        }
    }
}
#endif
