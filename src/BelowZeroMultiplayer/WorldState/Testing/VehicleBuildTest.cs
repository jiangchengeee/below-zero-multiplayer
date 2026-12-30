#if BZM_E2E
using System;
using System.Collections;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        private string _builtCab, _builtModule;
        private double _buildStart;
        private bool _builtConnected, _trainReady;
        private string _buildFailure;

        // Isolated save. Exercise native construction (including the constructor
        // robots) after recipe acceptance, without requiring an unlocked blueprint.
        private IEnumerator BuildTrain(string dir, bool solo)
        {
            var request = new TaskResult<GameObject>();
            yield return CraftData.InstantiateFromPrefabAsync(TechType.Constructor, request, false);
            var root = request.Get();
            root.transform.position = Player.main.transform.position + new Vector3(0,6,solo ? -18 : 18);
            root.SetActive(true);
            yield return null;
            var bay = root.GetComponentInChildren<Constructor>(true);
            AccessTools.Method(typeof(Constructor),"Deploy").Invoke(bay,new object[]{true});
            yield return new WaitForSeconds(2);
            var input = root.GetComponentInChildren<ConstructorInput>(true);
            Vector3 pos = Player.main.transform.position + Vector3.forward * 14;
            if (solo) pos=new Vector3(pos.x,3,Player.main.transform.position.z-14);
            foreach (var tech in solo ? new[]{TechType.SeaTruck} : new[]{TechType.SeaTruck, TechType.SeaTruckStorageModule})
            {
                var spawn = bay.GetItemSpawnPoint(tech);
                spawn.SetPositionAndRotation(pos, Quaternion.LookRotation(Vector3.left));
                var action = (IEnumerator)AccessTools.Method(typeof(ConstructorInput),"OnCraftingBeginAsync")
                    .Invoke(input, new object[]{tech, 4f});
                yield return action;
                yield return null;
                SeaTruckSegment found = null;
                foreach (var t in FindObjectsOfType<SeaTruckSegment>())
                    if (Vector3.Distance(t.transform.position,pos)<3 && t.isMainCab == (tech==TechType.SeaTruck)) found=t;
                if (found == null) { _buildFailure="missing native "+tech; yield break; }
                Log.LogInfo("BZM-E2E built " + tech + " id=" + UidOf(found.transform));
                if (!solo)
                {
                    if (found.isMainCab) _builtCab=UidOf(found.transform);
                    else _builtModule=UidOf(found.transform);
                }
                var fx = found.GetComponentInChildren<VFXConstructing>();
                while (fx != null && !fx.isDone) yield return null;
                if (solo)
                {
                    string uid=UidOf(found.transform);
                    while (Vehicles.IsBuildingVehicle(uid)) yield return null;
                    if (found.transform.position.y>0) { _buildFailure="cab frozen above sea"; yield break; }
                    var previous=LocalCabin();
                    if (previous!=null) previous.Exit(null,true,false,null,null);
                    Player.main.SetPosition(found.exitPosition.position);
                    found.EnterHatch(Player.main);
                    if (found.motor.IsPiloted() && !CanPublishVehicleEntity(uid))
                    { _buildFailure="solo hatch bypassed authority"; yield break; }
                    while (!found.motor.IsPiloted() || !CanPublishVehicleEntity(uid)) yield return null;
                    yield return new WaitForSeconds(4);
                    if (!found.motor.StopPiloting()) { _buildFailure="solo exit"; yield break; }
                    yield return new WaitForSeconds(4);
                    Destroy(root);
                    File.WriteAllText(Path.Combine(dir,"solo.tmp"),uid);
                    File.Move(Path.Combine(dir,"solo.tmp"),Path.Combine(dir,"solo.txt"));
                    yield break;
                }
                pos += Vector3.right * 8;
                yield return new WaitForSeconds(1);
            }
            Destroy(root);
            File.WriteAllLines(Path.Combine(dir,"built.tmp"),new[]{_builtCab,_builtModule});
            File.Move(Path.Combine(dir,"built.tmp"),Path.Combine(dir,"built.txt"));
        }

        private double _badJointAt;
        private void VerifyJoint(string dir, string role)
        {
            var cab=Motion.FindTruckSegmentByUid(_builtCab);
            var module=Motion.FindTruckSegmentByUid(_builtModule);
            var rear=cab.rearConnection;
            var front=module.frontConnection;
            float gap=Vector3.Distance(rear.connectionPoint.position,front.connectionPoint.position);
            if (gap>0.02f || module.transform.parent!=cab.transform || rear.GetConnection()!=front || front.GetConnection()!=rear)
            {
                if (_badJointAt==0) _badJointAt=Clock.Elapsed.TotalSeconds;
                if (Clock.Elapsed.TotalSeconds-_badJointAt>0.15)
                    throw new Exception($"module gap={gap:F3} parent={module.transform.parent==cab.transform}");
                return;
            }
            _badJointAt=0;
            if (_gapInjected && _rideLeg==1 && !File.Exists(Path.Combine(dir,"joint-"+role+".txt")))
                File.WriteAllText(Path.Combine(dir,"joint-"+role+".txt"),$"gap={gap:F4}");
        }

        private bool AwaitBuiltTrain(string dir,string role)
        {
            if (_trainReady) { VerifyJoint(dir,role); return true; }
            string ids = Path.Combine(dir,"built.txt");
            bool solo=File.Exists(Path.Combine(dir,"solo-launch"));
            if (_buildStart == 0)
            {
                _buildStart=Clock.Elapsed.TotalSeconds;
                if (role=="host" || (solo && role=="guest")) StartCoroutine(BuildTrain(dir,role=="guest"));
            }
            if (_buildFailure!=null) throw new Exception(_buildFailure);
            if (Clock.Elapsed.TotalSeconds-_buildStart>50) throw new Exception("new train timeout "+role+" cab="+_builtCab+" module="+_builtModule);
            if (!File.Exists(ids)) return false;
            if (solo)
            {
                string file=Path.Combine(dir,"solo.txt");
                if (!File.Exists(file)) return false;
                var single=Motion.FindTruckSegmentByUid(File.ReadAllText(file));
                if (single==null || !single.isMainCab || single.transform.position.y>0) return false;
                File.WriteAllText(Path.Combine(dir,"solo-"+role+".txt"),"launched");
            }
            var keys=File.ReadAllLines(ids);
            _builtCab=keys[0]; _builtModule=keys[1];
            var cab=Motion.FindTruckSegmentByUid(_builtCab);
            var module=Motion.FindTruckSegmentByUid(_builtModule);
            if (cab==null || module==null) return false;
            int count=0;
            foreach(var seg in FindObjectsOfType<SeaTruckSegment>())
                if (UidOf(seg.transform)==_builtCab || UidOf(seg.transform)==_builtModule) count++;
            if (count!=2) throw new Exception("duplicate vehicle IDs");
            if (role=="host" && !_builtConnected)
            {
                module.frontConnection.SetConnectedTo(cab.rearConnection);
                _builtConnected=true;
            }
            if(module.frontConnection.GetConnection()!=cab.rearConnection || cab.rearConnection.GetConnection()!=module.frontConnection) return false;
            if (module.transform.parent!=cab.transform || Vector3.Distance(module.frontConnection.connectionPoint.position,cab.rearConnection.connectionPoint.position)>0.02f) return false;
            File.WriteAllText(Path.Combine(dir,"built-"+role+".txt"),"unique connected");
            if(role!="reopen" && (!File.Exists(Path.Combine(dir,"built-host.txt")) || !File.Exists(Path.Combine(dir,"built-guest.txt")))) return false;
            _trainReady=true;
            return true;
        }
    }
}
#endif
