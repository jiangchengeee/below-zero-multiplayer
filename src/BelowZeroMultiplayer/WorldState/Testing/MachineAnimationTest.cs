#if BZM_E2E
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        private readonly List<Component> _fxDevices = new List<Component>();
        private readonly List<GameObject> _fxRoots = new List<GameObject>();
        private int _fxStep = -1;
        private double _fxSince;
        private string _fxError;
        private double _nextFxLog;

        private readonly Dictionary<Transform, Quaternion> _closedPanels = new Dictionary<Transform, Quaternion>();

        private IEnumerator LoadFxDevices()
        {
            foreach (var module in new[] { TechType.SeaTruckFabricator, TechType.SeaTruckFabricatorModule })
            {
                var request = CraftData.GetPrefabForTechTypeAsync(module,verbose:false);
                yield return request;
                var prefab = request.GetResult();
                if (prefab == null) { Log.LogInfo("BZM-E2E no prefab " + module); continue; }
                var station = prefab.GetComponentInChildren<GhostCrafter>(true);
                Log.LogInfo($"BZM-E2E query {module} prefab={prefab.name} station={station}");
                foreach (var holder in prefab.GetComponentsInChildren<PrefabPlaceholder>(true))
                {
                    if (station != null) break;
                    var lookup = UWE.PrefabDatabase.GetPrefabAsync(holder.prefabClassId);
                    yield return lookup;
                    if (lookup.TryGetPrefab(out var child) && child != null)
                    {
                        station = child.GetComponentInChildren<GhostCrafter>(true);
                        Log.LogInfo($"BZM-E2E placeholder {child.name} station={station}");
                    }
                    lookup.Release();
                }
                if (station == null)
                    foreach (var active in FindObjectsOfType<Fabricator>())
                        if (active.GetComponentInParent<SeaTruckSegment>() != null) { station = active; break; }
                if (station == null)
                {
                    foreach (var entry in UWE.PrefabDatabase.prefabFiles)
                    {
                        if (entry.Value.IndexOf("fabricator",StringComparison.OrdinalIgnoreCase)<0) continue;
                        Log.LogInfo("BZM-E2E prefab file " + entry.Value);
                        if (entry.Value.IndexOf("truck",StringComparison.OrdinalIgnoreCase)<0) continue;
                        var lookup = UWE.PrefabDatabase.GetPrefabAsync(entry.Key);
                        yield return lookup;
                        if (lookup.TryGetPrefab(out var child) && child != null)
                            station = child.GetComponentInChildren<GhostCrafter>(true);
                        lookup.Release();
                        if (station != null) break;
                    }
                }
                if (station == null || station.GetComponent<SeaTruckSegment>() != null) continue;
                var copy = Instantiate(station.gameObject);
                copy.transform.position = Player.main.transform.position + Vector3.up * 38;
                copy.SetActive(true);
                yield return null;
                _mobilePrinter = copy.GetComponent<GhostCrafter>();
                _mobilePrinter.enabled = false;
                var identity = copy.GetComponent<UniqueIdentifier>() ?? copy.AddComponent<PrefabIdentifier>();
                identity.Id = "fx-mobile-print";
                _fxRoots.Add(copy);
                Log.LogInfo("BZM-E2E mobile printer " + module + " " + _mobilePrinter.GetType().Name);
                break;
            }
            if (_mobilePrinter == null) { _fxError = "missing mobile printer"; yield break; }
            foreach (var tech in new[] { TechType.Fabricator, TechType.Workbench,
                                         TechType.BatteryCharger, TechType.PowerCellCharger, TechType.SmallLocker, TechType.Locker, TechType.Fridge, TechType.SmallStorage })
            {
                var result = new TaskResult<GameObject>();
                yield return CraftData.InstantiateFromPrefabAsync(tech, result, false);
                var go = result.Get();
                if (go == null) { _fxError = "missing prefab " + tech; yield break; }
                go.transform.position = Player.main.transform.position + Vector3.up * (8 + _fxDevices.Count * 3);
                go.SetActive(true);
                yield return null;
                Component machine = go.GetComponentInChildren<GhostCrafter>();
                if (machine == null) machine = go.GetComponentInChildren<Charger>();
                if (machine == null) machine = go.GetComponentInChildren<StorageContainer>();
                if (machine is StorageContainer box && box.animator == null)
                {
                    var doors = CabinetDoors(box);
                    if (doors.Count != (tech == TechType.Locker ? 2 : 1))
                    { _fxError = "missing door " + tech; yield break; }
                    foreach (var panel in doors) _closedPanels.Add(panel.Leaf, panel.Closed);
                }
                if (machine == null) { _fxError = "missing component " + tech; yield break; }
                var id = machine.GetComponentInParent<UniqueIdentifier>();
                if (id == null) id = go.AddComponent<PrefabIdentifier>();
                id.Id = "fx-probe-" + tech;
                // Keep distance checks from closing the menu on the next frame.
                if (machine is GhostCrafter crafter) crafter.enabled = false;
                if (machine is Charger charger)
                {
                    bool power = tech == TechType.PowerCellCharger;
                    foreach (var cell in power ? new[] { TechType.PowerCell, TechType.PrecursorIonPowerCell }
                                               : new[] { TechType.Battery, TechType.PrecursorIonBattery })
                    {
                        var item = new TaskResult<GameObject>();
                        yield return CraftData.InstantiateFromPrefabAsync(cell, item, false);
                        try { ProbeSlot(charger, item.Get(), cell); }
                        catch (Exception ex) { _fxError = "slot " + cell + ": " + ex; }
                        if (_fxError != null) yield break;
                    }
                }
                _fxRoots.Add(go); _fxDevices.Add(machine);

            }
        }

        private void ProbeSlot(Charger charger, GameObject battery, TechType cell)
        {
            var world = AccessTools.Field(Session.Containers.GetType(), "_world").GetValue(Session.Containers);
            var equipment = (Equipment)ChargerEquipment.GetValue(charger);
            var slot = charger.slotDefinitions[0];
            bool ion = Charger.ionTechTypes.Contains(cell);
            // Exercise the same callbacks as container restore, without publishing test items.
            Action check = () =>
            {
                var pickup = battery.GetComponent<Pickupable>();
                if (battery.activeInHierarchy) pickup.Pickup(false);
                if (!equipment.AddItem(slot.id, new InventoryItem(pickup), true))
                    throw new Exception("install rejected");
                if (slot.battery.activeSelf == ion || slot.batteryIon.activeSelf != ion ||
                    !charger.animator.GetBool((int)ChargerOpenHash.GetValue(charger)))
                    throw new Exception("wrong installed model");
                equipment.RemoveItem(slot.id, true, false);
                if (slot.battery.activeSelf || slot.batteryIon.activeSelf ||
                    charger.animator.GetBool((int)ChargerOpenHash.GetValue(charger)))
                    throw new Exception("slot remained visible");
            };
            try { AccessTools.Method(world.GetType(), "RunApplying").Invoke(world, new object[] { check }); }
            finally { Destroy(battery); }
            Log.LogInfo("BZM-E2E FX slot checked " + cell);
        }

        internal bool TickMachineAnimationForTest(string dir, string role)
        {
            string PathFor(string name) => Path.Combine(dir, "fx-" + name + ".txt");
            double now = Clock.Elapsed.TotalSeconds;
            if (_fxStep == -1)
            {
                _fxStep = 0;
                _fxSince = now;
                StartCoroutine(LoadFxDevices());
            }
            if (_fxStep == 4)
            {
                if (TickGripProbe(dir, role)) { _fxStep++; _fxSince = now; }
                return false;
            }
            if (_fxStep == 5)
            {
                if (ProbeActions(dir, role, now)) { _fxStep++; _fxSince = now; }
                return false;
            }
            if (_fxStep == 6) return ProbeLife(dir, role, now);
            if (_fxError != null || now - _fxSince > 45)
                throw new Exception(_fxError ?? ("timeout step " + _fxStep + " loaded " + _fxDevices.Count));
            if (_fxDevices.Count != 8) return false;
            if (_fxStep == 0)
            {
                File.WriteAllText(PathFor(role), "ready");
                _fxStep++;
            }
            if (!File.Exists(PathFor("host")) || !File.Exists(PathFor("guest"))) return false;
            bool open = _fxStep != 3, work = _fxStep == 2;
            string sent = PathFor("sent" + _fxStep), seen = PathFor("seen" + _fxStep);
            if (role == "guest" && !File.Exists(sent))
            {
                foreach (var machine in _fxDevices)
                {
                    if (machine is StorageContainer storage)
                    {
                        AccessTools.Property(typeof(StorageContainer), "open").SetValue(storage, open);
                    }
                    else if (machine is Charger c)
                    {
                        if (_fxStep == 2) continue;
                        ChargerOpened.SetValue(c, open);
                        AccessTools.Method(typeof(Charger), open ? "OnOpen" : "OnCloseCallback")
                            .Invoke(c, open ? null : new object[] { null });
                    }
                    else
                    {
                        AccessTools.Property(typeof(GhostCrafter), "opened").SetValue(machine, open);
                        AccessTools.Property(typeof(Crafter), "state").SetValue(machine, work);
                    }
                }
                File.WriteAllText(sent, "1");
            }
            if (!File.Exists(sent)) return false;

            if (work && !ProbeBuilds(dir, role, now)) return false;
            if (role == "host")
            {
                foreach (var machine in _fxDevices)
                {
                    if (NativeFlags(machine) != 0) throw new Exception("remote changed native state");
                    if (machine is StorageContainer storage)
                    {
                        if (storage.animator != null && storage.animator.GetBool(storage.animatorParam) != open)
                            return false;
                    }
                    else if (machine is Charger c)
                    {
                        if (c.animator.GetBool((int)ChargerOpenHash.GetValue(c)) != open) return false;
                    }
                    else
                    {
                        var f = machine as Fabricator;
                        var a = f != null ? f.animator : ((Workbench)machine).animator;
                        if (a.GetBool(f != null ? AnimatorHashID.open_fabricator : AnimatorHashID.open_workbench) != open
                            || a.GetBool(f != null ? AnimatorHashID.fabricating : AnimatorHashID.working) != work) return false;
                    }
                }
                foreach (var panel in _closedPanels)
                {
                    float degrees = Quaternion.Angle(panel.Value, panel.Key.localRotation);
                    if (open ? degrees < 60 : degrees > 0.1f) return false;
                }
                File.WriteAllText(seen, $"devices=8 panels={_closedPanels.Count} open={open} working={work} native=idle");
            }
            if (!File.Exists(seen)) return false;
            _fxSince = now;
            if (++_fxStep != 4) return false;
            foreach (var root in _fxRoots) Destroy(root);
            if (role == "host") File.WriteAllText(PathFor("verified"), "8 devices, open / work / closed");
            return false;
        }

        private static readonly TechType[] VehiclesToBuild =
            { TechType.SeaTruck, TechType.Exosuit, TechType.SeaTruckStorageModule, TechType.Hoverbike };
        private readonly VFXConstructing[] _assemblyFx = new VFXConstructing[VehiclesToBuild.Length];
        private int _printStep;
        private double _printNext;

        private GhostCrafter _mobilePrinter;
        private int _batch;
        private int _previousGhost;
        private bool ProbeBatch(string dir, string role)
        {
            if (_batch == 4) return true;
            string file = Path.Combine(dir, "batch-" + _batch + ".txt");
            string key = MachineKey(_mobilePrinter);
            TechType product = _batch == 2 ? TechType.HeatBlade : TechType.Battery;
            if (role == "guest" && !File.Exists(file + ".sent"))
            {
                var logic = _mobilePrinter.crafterLogic;
                logic.ResetCrafter();
                if (_batch < 3)
                {
                    if (!logic.Craft(product,1000)) throw new Exception("mobile printer rejected");
                    logic.timeCraftingBegin -= 600;
                    logic.timeCraftingEnd -= 600;
                }
                File.WriteAllText(file + ".sent", key);
            }
            if (role == "host" && File.Exists(file + ".sent"))
            {
                if (_batch == 3)
                {
                    if (_builds.ContainsKey(key) || _mobilePrinter.ghost.itemSpawnPoint.Find("BZM print preview") != null) return false;
                    File.WriteAllText(file, "cleared");
                }
                else
                {
                    if (!_builds.TryGetValue(key,out var view) || !(view is PrintView pv) || view.Product != product ||
                        pv.Ghost == null || pv.Ghost.GetInstanceID() == _previousGhost ||
                        pv.Ghost.GetComponentInChildren<Renderer>() == null) return false;
                    if (_mobilePrinter.crafterLogic.currentTechType != TechType.None) throw new Exception("remote craft changed recipe");
                    if (_mobilePrinter.ghost.itemSpawnPoint.GetComponentsInChildren<CrafterGhostModel>().Length != 1)
                        throw new Exception("overlapping print previews");
                    _previousGhost = pv.Ghost.GetInstanceID();
                    File.WriteAllText(file,product.ToString());
                }
            }
            if (File.Exists(file)) _batch++;
            return false;
        }

        private bool ProbeBuilds(string dir, string role, double now)
        {
            if (_printStep == 3) return ProbeBatch(dir, role);
            var path = Path.Combine(dir, "print-" + _printStep + ".txt");
            var keys = new List<string> { MachineKey(_fxDevices[0]), MachineKey(_fxDevices[1]) };
            foreach (var vehicle in VehiclesToBuild) keys.Add("vfx-preview-" + vehicle);
            float progress = _printStep == 0 ? .25f : .8f;
            if (role == "guest" && now >= _printNext)
            {
                _printNext = now + .4;
                // Native begin and stop callbacks on disposable fixture objects.
                // No menu, inventory, real vehicle or persistent base is involved.
                for (int n=0; n<2; n++)
                {
                    var logic = ((GhostCrafter)_fxDevices[n]).crafterLogic;
                    if (_printStep == 2) { logic.ResetCrafter(); continue; }
                    if (logic.currentTechType == TechType.None && !logic.Craft(n == 0 ? TechType.Battery : TechType.HeatBlade, 1000f))
                        throw new Exception("fixture craft rejected");
                    if (!_sources.ContainsKey(keys[n])) throw new Exception("missing native print source " + keys[n]);
                    logic.timeCraftingBegin = DayNightCycle.main.timePassedAsFloat - progress * 1000;
                    logic.timeCraftingEnd = logic.timeCraftingBegin + 1000;
                }
                for (int n = 0; n < VehiclesToBuild.Length; n++)
                {
                    string key = keys[2+n];
                    if (_assemblyFx[n] == null && _printStep == 0)
                    {
                        var root = new GameObject("BZM construction fixture");
                        root.transform.position = Player.main.transform.position + Vector3.up * (20+n*12);
                        root.AddComponent<PrefabIdentifier>().Id = key.Substring(1);
                        _fxRoots.Add(root);
                        var vfx = _assemblyFx[n] = root.AddComponent<VFXConstructing>();
                        vfx.enabled = false;
                        CrafterLogic.NotifyCraftEnd(root, VehiclesToBuild[n]);
                        vfx.timeToConstruct = 1000;
                        vfx.StartConstruction();
                        if (!_sources.ContainsKey(key)) throw new Exception("missing construction source " + key);
                    }
                    _assemblyFx[n].constructed = _printStep == 2 ? 1f : progress;
                }
            }
            if (role == "host")
            {
                string report = "";
                foreach (string key in keys)
                {
                    bool found = _builds.TryGetValue(key, out var build);
                    if (_printStep == 2)
                    {
                        if (found) return false;
                        continue;
                    }
                    if (!found)
                    {
                        if (now - _fxSince > 14) throw new Exception("missing preview " + key);
                        return false;
                    }
                    List<Material> materials;
                    if (build is PrintView print)
                    {
                        if (print.Ghost == null) return false;
                        materials = (List<Material>)AccessTools.Field(typeof(CrafterGhostModel), "ghostMaterials").GetValue(print.Ghost);
                    }
                    else
                    {
                        var assembly = (AssemblyView)build;
                        materials = assembly.Materials;
                        if (build.Product == TechType.SeaTruck && assembly.Bots.Count == 0 && now - _fxSince < 3) return false;
                        File.WriteAllText(Path.Combine(dir,"bots-" + build.Product + ".txt"),assembly.Bots.Count.ToString());
                    }
                    var mat = materials.Find(m => m != null && m.IsKeywordEnabled("FX_BUILDING"));
                    if (mat == null || Mathf.Abs(mat.GetFloat(ShaderPropertyID._Built) - progress) > .01f)
                    {
                        if (now - _fxSince > 16) throw new Exception("missing progress " + key + " materials=" + materials.Count + " progress=" + build.Progress);
                        return false;
                    }
                    var root = build is PrintView pv ? pv.Ghost.gameObject : ((AssemblyView)build).preview;
                    if (root == null || root.GetComponentInChildren<Pickupable>() != null ||
                        root.GetComponentInChildren<SeaTruckMotor>() != null) throw new Exception("gameplay component in visual");
                    if (root.GetComponentsInChildren<Renderer>().Length == 0) return false;
                    if (!File.Exists(Path.Combine(dir, build.Product + "-" + _printStep + "-45.png")))
                        CaptureModel(dir, build.Product + "-" + _printStep, root.transform);
                    report += build.Product + "@" + progress.ToString("F2", Wire) + " ";
                }
                File.WriteAllText(path, _printStep == 2 ? "cleared" : report.Trim());
            }
            if (File.Exists(path)) { _printStep++; _printNext = 0; }
            return false;
        }

        private static void CaptureGrip(string dir, RemotePlayers.RemotePlayer rp)
        {
            var root = rp.Go.transform;
            CaptureModel(dir, "grip-view", root, true);
        }

        private static void CaptureModel(string dir, string name, Transform root, bool player = false)
        {
            var renderers = root.GetComponentsInChildren<Renderer>();
            if (renderers.Length == 0) throw new Exception("no renderers: " + name);
            var bounds = renderers[0].bounds;
            foreach (var r in renderers) if (r.enabled) bounds.Encapsulate(r.bounds);
            var obj = new GameObject("BZM pose camera");
            var cam = obj.AddComponent<Camera>();
            cam.enabled = false;
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Color.gray;
            cam.nearClipPlane = 0.03f;
            cam.fieldOfView = 48f;
            cam.cullingMask = 1 << 30;
            var layers = new Dictionary<GameObject,int>();
            var rt = RenderTexture.GetTemporary(520, 620, 24);
            var original = RenderTexture.active;
            var tex = new Texture2D(520, 620, TextureFormat.RGB24, false);
            try
            {
                foreach (var r in root.GetComponentsInChildren<Renderer>(true))
                {
                    if (!layers.ContainsKey(r.gameObject)) layers.Add(r.gameObject, r.gameObject.layer);
                    r.gameObject.layer = 30;
                }
                cam.targetTexture = rt;
                var center = player ? root.position - Vector3.up * 0.39f : bounds.center;
                float distance = player ? 2.35f : Mathf.Max(.2f, bounds.extents.magnitude * 3f);
                cam.farClipPlane = distance * 2f;
                foreach (int angle in player ? new[]{0,65} : new[]{45})
                {
                    cam.transform.position = center + Quaternion.AngleAxis(angle,Vector3.up) * (player ? root.forward : new Vector3(0,.18f,1)) * distance;
                    cam.transform.LookAt(center);
                    cam.Render();
                    RenderTexture.active = rt;
                    tex.ReadPixels(new Rect(0,0,520,620),0,0);
                    tex.Apply();
                    File.WriteAllBytes(Path.Combine(dir,name + "-" + angle + ".png"),tex.EncodeToPNG());
                }
            }
            finally
            {
                foreach (var pair in layers) pair.Key.layer = pair.Value;
                RenderTexture.active = original;
                cam.targetTexture = null;
                RenderTexture.ReleaseTemporary(rt);
                Destroy(tex);
                Destroy(obj);
            }
        }

        // Only the remote visual is exercised. Do not call OnKill in a shared
        // scenario: it can drop real inventory or clear a permanent-death slot.
        private bool ProbeLife(string dir, string role, double now)
        {
            string death = Path.Combine(dir, "life-death.txt");
            string reset = Path.Combine(dir, "life-reset.txt");
            if (File.Exists(reset)) return true;
            if (now - _fxSince > 10) throw new Exception("life animation timeout");
            if (role == "guest")
            {
                if (now - _fxSince < .6) return false;
                if (!File.Exists(death + ".sent"))
                {
                    QueuePlayerTrigger(Animator.StringToHash("player_death"));
                    File.WriteAllText(death + ".sent", "sent");
                }
                if (File.Exists(death) && !File.Exists(reset + ".sent"))
                {
                    File.WriteAllText(reset + ".sent", "sent");
                    Signal(Gesture.Revive);
                    RequestFullAnimation();
                }
                return false;
            }
            foreach (var rp in Peers.Active.Values)
            {
                var a = rp.Animator;
                if (a == null) continue;
                var clips = new List<string>();
                for (int layer = 0; layer < a.layerCount; layer++)
                    foreach (var info in a.GetCurrentAnimatorClipInfo(layer))
                        if (info.clip != null && info.weight > .05f) clips.Add(info.clip.name);
                string dying = clips.Find(c => c.IndexOf("death",StringComparison.OrdinalIgnoreCase) >= 0
                    || c.IndexOf("die",StringComparison.OrdinalIgnoreCase) >= 0);
                if (dying != null && !File.Exists(death)) File.WriteAllText(death,dying);
                if (File.Exists(reset + ".sent") && dying == null && clips.Count > 0 && rp.Gesture == Gesture.None &&
                    !a.GetBool("piloting_seatruck") && !a.GetBool("is_underwater"))
                    File.WriteAllText(reset,"standing");
                if (now > _nextFxLog)
                {
                    _nextFxLog = now + .5;
                    Log.LogInfo("BZM-E2E life clips " + string.Join(",",clips));
                }
            }
            return false;
        }

        private int _actionStep;
        private bool ProbeActions(string dir, string role, double now)
        {
            string[] actions = { "Scanner", "Welder", "LaserCutter", "Reach", "Eat", "Drink", "Heal" };
            if (_actionStep == actions.Length) return true;
            string next = actions[_actionStep];
            string seen = Path.Combine(dir, "action-" + _actionStep + ".txt");
            if (now - _fxSince > 12) throw new Exception("action timeout " + next);
            bool tool = _actionStep < 3;
            if (role == "guest")
            {
                _fxHeld = tool ? next : "";
                if (now > _printNext)
                {
                    _printNext = now + .7;
                    if (tool) _net.SendReliable("ANIM", "#tool1:" + next);
                    else Signal((Gesture)Enum.Parse(typeof(Gesture), next));
                }
            }
            else foreach (var rp in Peers.Active.Values)
            {
                if (tool ? rp.HeldTech == next && rp.Tool.Visible :
                    rp.Gesture.ToString() == next && rp.IK != null && rp.IK.enabled && rp.Reach != null &&
                    rp.IK.solver.rightHandEffector.target == rp.Reach && rp.IK.solver.rightHandEffector.positionWeight > .45f)
                    File.WriteAllText(seen, next);
            }
            if (!File.Exists(seen)) return false;
            _actionStep++;
            _printNext = 0;
            _fxSince = now;
            _fxHeld = null;
            return _actionStep == actions.Length;
        }

        private string _fxHeld;
        private int _gripStep;
        private bool TickGripProbe(string dir, string role)
        {
            string[] steps = { "Knife", "swipe1", "swipe2", "Seaglide", "HeatBlade", "" };
            if (_gripStep == steps.Length) return true;
            double now = Clock.Elapsed.TotalSeconds;
            string next = steps[_gripStep];
            string seen = Path.Combine(dir, "grip-" + _gripStep + ".txt");
            if (now - _fxSince > 12) throw new Exception("grip timeout " + next);
            if (role == "guest")
            {
                if (next.StartsWith("swipe"))
                {
                    if (!File.Exists(seen + ".sent") && now - _fxSince > 0.8)
                    {
                        Player.main.playerAnimator.Play(next == "swipe1" ? SwipeA : SwipeB, 1, 0f);
                        File.WriteAllText(seen + ".sent", next);
                    }
                }
                else _fxHeld = next;
            }
            else
            {
                foreach (var rp in Peers.Active.Values)
                {
                    var a = rp.Animator;
                    if (a == null) continue;
                    if (next.StartsWith("swipe"))
                    {
                        foreach (var clip in a.GetCurrentAnimatorClipInfo(1))
                            if (clip.clip.name == "view_knife_" + next) File.WriteAllText(seen, clip.clip.name);
                        continue;
                    }
                    bool knife = next == "Knife" || next == "HeatBlade";
                    bool glide = next == "Seaglide";
                    if (now >= _nextFxLog)
                    {
                        _nextFxLog = now + 2;
                        Log.LogInfo($"BZM-E2E Grip expected={next} held={rp.HeldTech} model={rp.HeldModel != null} left={rp.LeftGrip != null} knife={a.GetBool("holding_knife")} seaglide={a.GetBool("holding_seaglide")}");
                    }
                    if (rp.HeldTech != next || (rp.HeldModel != null) != (next != "")) continue;
                    if (a.GetBool("holding_knife") != knife || a.GetBool("holding_seaglide") != glide) continue;
                    if (rp.HeldModel != null && !rp.HeldModel.transform.IsChildOf(rp.Go.transform)) continue;
                    if (glide && (rp.LeftGrip == null || rp.IK == null || !rp.IK.enabled ||
                        rp.IK.solver.leftHandEffector.target != rp.LeftGrip)) continue;
                    if (glide)
                    {
                        if (now - _fxSince < 1.5) continue;
                        Transform model = rp.HeldModel.transform;
                        if (rp.RightGrip == null || rp.IK.solver.rightHandEffector.target != rp.RightGrip
                            || model.parent != rp.Go.transform || model.localPosition.y > -0.25f
                            || Vector3.Dot(model.forward, rp.Go.transform.forward) < 0.98f
                            || Mathf.Abs(rp.LeftGrip.position.y - rp.RightGrip.position.y) > 0.04f)
                            throw new Exception("Seaglide grip plane or mount incorrect");
                        CaptureGrip(dir, rp);
                    }
                    if (knife && rp.LeftGrip != null) throw new Exception("stale grip");
                    File.WriteAllText(seen, $"held={next} knife={knife} seaglide={glide} leftTarget={rp.LeftGrip != null}");
                }
            }
            if (!File.Exists(seen)) return false;
            _gripStep++;
            _fxSince = now;
            if (_gripStep != steps.Length) return false;
            _fxHeld = null;
            return true;
        }
    }
}
#endif
