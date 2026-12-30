#if BZM_E2E
using System;
using System.IO;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    public partial class Plugin
    {
        private int _rideLeg, _rideStep;
        private double _rideSince, _lossCheckStart;
        private SeaTruckSegment _rideCab;
        private Vector3 _rideStart, _rideLocal;
        private Quaternion _rideRotation;
        private bool _sawRemotePilot, _gapInjected;

        // Inject only the input axis. The native motor, rigidbody, ground
        // controller, seat and exit interactions all execute normally.
        [HarmonyLib.HarmonyPatch(typeof(GameInput), "GetMoveDirection", new Type[0])]
        private static class RideInput
        {
            internal static Vector3 Axis;
            internal static double Until;
            internal static void Set(Vector3 axis, double seconds)
            {
                Axis = axis;
                Until = Clock.Elapsed.TotalSeconds + seconds;
            }
            private static void Postfix(ref Vector3 __result)
            {
                if (Clock.Elapsed.TotalSeconds < Until) __result = Axis;
            }
        }

        private bool _nativeRide, _reverseLeg, _tiltExit;
        private int _exitFrame;
        private int _rideSeconds = 4, _rideLegs = 2;
        private double _walkStart;
        private float _walkPeak, _walkHeight, _peakTilt;
        private double _reaction, _remoteReaction;
        private long _driveTicks;
        private Vector3 _remoteStart;
        private bool _staleCabinChecked;

        internal void InjectStaleCabinForTest(string dir)
        {
            if (_staleCabinChecked) return;
            _staleCabinChecked = true;
            if (!File.Exists(Path.Combine(dir, "inject-stale-cabin"))) return;
            var player = Player.main;
            var cab = LocalCabin();
            if (cab == null || UidOf(cab.transform) != File.ReadAllText(Path.Combine(dir, "late-cab.txt")))
                throw new Exception("expected a restored interior before fault injection");
            player.SetPosition(cab.transform.position + Vector3.right * 64f);
            File.WriteAllText(Path.Combine(dir, "stale-cabin.txt"),
                $"player={player.transform.position:F2} cab={cab.transform.position:F2} inside={LocalCabin()==cab} underwater={player.IsUnderwater()}");
        }

        private int _lateStep;
        private double _lateAt;
        private Vector3 _lateStart;

        // Move before the guest finishes loading. Observe the real spawn
        // before the normal ride test uses the native entry interaction.
        internal bool TickLateJoinForTest(string dir, string role)
        {
            if (_lateStep == 5) return true;
            if (role == "host" && _lateStep == 0
                && !File.Exists(Path.Combine(dir, "guest-loading.txt"))) return false;
            double now = Clock.Elapsed.TotalSeconds;
            if (_lateStep == 0) { _lateAt = now; _lateStep = 1; }
            double age = now - _lateAt;
            if (age > 45) throw new Exception("timeout stage " + _lateStep);
            string file = Path.Combine(dir, "late-cab.txt");
            if (role == "guest")
            {
                if (age < 3 || !File.Exists(file)) return false;
                var cab = Motion.FindTruckSegmentByUid(File.ReadAllText(file));
                var player = Player.main;
                float distance = cab == null ? -1 : Vector3.Distance(player.transform.position, cab.transform.position);
                float bed = Vector3.Distance(player.transform.position, player.GetRespawnPosition());
                bool inside = cab != null && LocalCabin() == cab;
                File.WriteAllText(Path.Combine(dir, "late-guest.txt"),
                    $"inside={inside} distance={distance:F2} bed={bed:F2} underwater={player.IsUnderwater()} held={_joinHeldTicks} fallSpeed={_joinMaxFallSpeed:F2} player={player.transform.position:F2} cab={cab?.transform.position}");
                _lateStep = 5;
                return true;
            }
            if (_lateStep == 1)
            {
                if (age < 4) return false;
                _rideCab = Motion.FindTruckSegmentByUid(EnterSeaTruckForTest());
                if (_rideCab == null) throw new Exception("missing cab");
                _lateStep++;
                return false;
            }
            string uid = UidOf(_rideCab.transform);
            if (_lateStep == 2)
            {
                if (age < 7) return false;
                if (RequestSeaTruckDriveForTest() != uid) throw new Exception("wrong cab");
                _lateStep++;
                return false;
            }
            if (_lateStep == 3)
            {
                if (!_rideCab.motor.IsPiloted() || !CanPublishVehicleEntity(uid)) return false;
                Session.Ownership.CheckDriverBeforeSampleForTest(uid);
                _lateStart = _rideCab.transform.position;
                _lateAt = now;
                _lateStep++;
                return false;
            }
            if (!_rideCab.motor.IsPiloted() || !CanPublishVehicleEntity(uid))
                throw new Exception($"lost driver before guest join pilot={_rideCab.motor.IsPiloted()} owner={CanPublishVehicleEntity(uid)} elapsed={age:F3}");
            _rideCab.transform.position = _lateStart + Vector3.left * (64f * Mathf.Clamp01((float)age / 8f));
            if (age < 10) return false;
            if (!_rideCab.motor.StopPiloting()) throw new Exception("cannot leave seat");
            File.WriteAllText(file, uid);
            File.WriteAllText(Path.Combine(dir, "late-host.txt"),
                $"start={_lateStart:F2} cab={_rideCab.transform.position:F2} bed={Player.main.GetRespawnPosition():F2}");
            _rideCab = null;
            _lateStep = 5;
            return true;
        }

        internal bool TickRideForTest(string dir, string role)
        {
            if (File.Exists(Path.Combine(dir, "build-vehicle")) && !AwaitBuiltTrain(dir,role)) return false;
            string parked = Path.Combine(dir, "ride-parked.txt");
            bool death = File.Exists(Path.Combine(dir,"death-loss"));
            if (death && (role=="reopen" || (_rideLeg==1 && _rideStep==0)))
            {
                if (_lossCheckStart==0) _lossCheckStart=Clock.Elapsed.TotalSeconds;
                if (Clock.Elapsed.TotalSeconds-_lossCheckStart>35) throw new Exception("missing death drop "+role);
                bool race=File.Exists(Path.Combine(dir,"race-loot"));
                if (!(race && (role=="reopen" || _raceTime!=0)) && !VerifyLoss(dir,role)) return false;
                if (role!="reopen" && (!File.Exists(Path.Combine(dir,"loss-host.txt")) || !File.Exists(Path.Combine(dir,"loss-guest.txt")))) return false;
                if (race && !RacePickup(dir,role)) return false;
            }
            if (role == "reopen")
            {
                string[] fields = File.ReadAllLines(parked);
                SeaTruckSegment restored = Motion.FindTruckSegmentByUid(fields[0]);
                if (restored == null) throw new Exception("missing parked cab");
                float Read(int i) => float.Parse(fields[i], System.Globalization.CultureInfo.InvariantCulture);
                Vector3 expected = new Vector3(Read(1), Read(2), Read(3));
                float distance = Vector3.Distance(restored.transform.position, expected);
                float rotation = Quaternion.Angle(restored.transform.rotation,
                    new Quaternion(Read(4), Read(5), Read(6), Read(7)));
                bool outside = File.Exists(Path.Combine(dir, "tilt-exit"));
                float fromCab = Vector3.Distance(Player.main.transform.position, restored.transform.position);
                string check = $"positionError={distance:F3} rotationError={rotation:F3} inside={LocalCabin()==restored} underwater={Player.main.IsUnderwater()} distance={fromCab:F2}";
                File.WriteAllText(Path.Combine(dir, "ride-reopen.txt"), check);
                if (distance > 0.5f || rotation > 2f || (outside
                    ? LocalCabin() != null || !Player.main.IsUnderwater() || fromCab > 12f
                    : LocalCabin() != restored))
                    throw new Exception(check);
                return true;
            }
            string driver = _rideLeg % 2 == 0 ? "host" : "guest";
            // Never let a later handoff consume an earlier ready/input/stopped file.
            string round = _rideLeg < 2 ? "" : (_rideLeg / 2 + 1) + "-";
            string prefix = Path.Combine(dir, "ride-" + round + driver + "-");
            bool drive = role == driver;
            double now = Clock.Elapsed.TotalSeconds;
            double age = now - _rideSince;
            if (_rideSince != 0 && age > 45)
                throw new Exception("timeout " + driver + " stage " + _rideStep);
            if (_rideStep == 0)
            {
                if (_rideCab == null)
                {
                    if (_builtCab!=null)
                    {
                        _rideCab=Motion.FindTruckSegmentByUid(_builtCab);
                        var previous=LocalCabin();
                        if (previous!=null) previous.Exit(null,true,false,null,null);
                        Player.main.SetPosition(_rideCab.exitPosition.position);
                        _rideCab.EnterHatch(Player.main);
                    }
                    else _rideCab = Motion.FindTruckSegmentByUid(EnterSeaTruckForTest());
                    if (_rideCab == null) throw new Exception("no cabin");
                }
                _rideSince = now;
                _rideStep++;
                return false;
            }
            Transform cab = _rideCab.transform;
            if (_rideStep == 1)
            {
                if (age < (_builtCab!=null ? 4 : 3)) return false;
                var start=cab.InverseTransformPoint(Player.main.transform.position);
                if (_builtCab!=null && (Mathf.Abs(start.y)>0.75f || start.magnitude>5 || Player.main.IsUnderwater()))
                    throw new Exception("hatch boarding failed "+start);
                if (LocalCabin() != _rideCab) throw new Exception("interior lost");
                _nativeRide = File.Exists(Path.Combine(dir, "native-ride"));
                _tiltExit = _rideLeg == 1 && File.Exists(Path.Combine(dir, "tilt-exit"));
                _reverseLeg = _nativeRide && driver == "guest" && File.Exists(Path.Combine(dir, "return-leg"));
                if (_rideLeg == 0 && File.Exists(Path.Combine(dir, "ride-rounds")))
                    _rideLegs = 2 * int.Parse(File.ReadAllText(Path.Combine(dir, "ride-rounds")));
                if (_nativeRide && int.TryParse(File.ReadAllText(Path.Combine(dir, "native-ride")), out int seconds))
                    _rideSeconds = Mathf.Clamp(seconds, 4, 30);
                _walkStart = _reaction = _remoteReaction = 0;
                _driveTicks = 0;
                _remoteStart = cab.position;
                _walkPeak = _walkHeight = _peakTilt = 0;
                _rideStart = cab.position;
                _rideRotation = cab.rotation;
                _rideLocal = cab.InverseTransformPoint(Player.main.transform.position);
                _sawRemotePilot = false;
                File.WriteAllText(prefix + role, "ready");
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (_rideStep == 2)
            {
                if (!File.Exists(prefix + (drive ? (role == "host" ? "guest" : "host") : driver))) return false;
                if (drive && RequestSeaTruckDriveForTest() != UidOf(cab)) throw new Exception("wrong cab");
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (_rideStep == 3 && drive)
            {
                if (!_rideCab.motor.IsPiloted() || !CanPublishVehicleEntity(UidOf(cab))) return false;
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (_rideStep == 4 && drive)
            {
                if (!_rideCab.motor.IsPiloted()) throw new Exception("lost seat");
                if (_nativeRide)
                {
                    if (age >= 2 && _walkStart == 0)
                    {
                        _rideStart = cab.position;
                        _walkStart = now;
                        RideInput.Set(_reverseLeg ? Vector3.back : Vector3.forward, _rideSeconds);
                        File.WriteAllText(prefix + "input.tmp", DateTime.UtcNow.Ticks.ToString());
                        File.Move(prefix + "input.tmp", prefix + "input");
                    }
                    // The shallow test route can send the hatch above the
                    // surface. Steer with the input axis, never teleport the cab.
                    if (_rideSeconds > 4 && _walkStart > 0 && now < RideInput.Until)
                    {
                        Vector3 level = Vector3.ProjectOnPlane(cab.forward, Vector3.up).normalized;
                        if (_reverseLeg) level = -level;
                        float correction = Mathf.Clamp((_rideStart.y - cab.position.y) * 0.3f, -0.6f, 0.6f);
                        RideInput.Axis = cab.InverseTransformDirection((level + Vector3.up * correction).normalized);
                    }
                    if (_walkStart > 0 && _reaction == 0 && Vector3.Distance(cab.position, _rideStart) > 0.05f)
                        _reaction = (now - _walkStart) * 1000;
                }
                else
                {
                    float t = Mathf.Clamp01(((float)age - 2f) / 8f);
                    cab.SetPositionAndRotation(_rideStart + Vector3.left * (64f * t),
                        Quaternion.AngleAxis(20f * t, Vector3.up) * _rideRotation);
                }
                if (age < _rideSeconds + 7) return false;
                File.WriteAllText(prefix + "before-exit.txt",
                    $"walkable={_rideCab.IsWalkable()} attached={_rideCab.rearConnection?.occupied} " +
                    $"attack={_rideCab.underCreatureAttack} angles={cab.eulerAngles:F2} position={cab.position:F2}");
                if (!_rideCab.motor.StopPiloting()) throw new Exception("cannot leave seat");
                File.WriteAllText(prefix + "stopped", "1");
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (!drive && _rideStep == 3)
            {
                foreach (RemotePlayers.RemotePlayer remote in Peers.Active.Values)
                    if (remote.Latest.Cabin == UidOf(cab) && remote.Latest.Pilot)
                        _sawRemotePilot = true;
                if (_nativeRide)
                {
                    var player = Player.main;
                    if (LocalCabin() != _rideCab || player.IsUnderwater())
                        throw new Exception("passenger lost interior during native drive");
                    if (!_gapInjected && _rideLeg == 1 && _sawRemotePilot
                        && File.Exists(Path.Combine(dir, "inject-module-gap")))
                    {
                        var module = Motion.FindTruckSegmentByUid(_builtModule);
                        module.transform.position -= cab.forward * 4.85f;
                        _gapInjected = true;
                        Log.LogInfo("BZM-E2E injected module gap");
                        return false;
                    }
                    if (_driveTicks == 0)
                    {
                        if (File.Exists(prefix + "input"))
                            _driveTicks = long.Parse(File.ReadAllText(prefix + "input"));
                        else _remoteStart = cab.position;
                    }
                    if (_driveTicks != 0 && _remoteReaction == 0 && Vector3.Distance(cab.position, _remoteStart) > 0.05f)
                        _remoteReaction = (DateTime.UtcNow.Ticks - _driveTicks) / 10000.0;
                    if (_driveTicks != 0 && _walkStart == 0 && Vector3.Distance(cab.position, _remoteStart) > 1f)
                    {
                        _walkStart = now;
                        _rideLocal = cab.InverseTransformPoint(player.transform.position);
                        RideInput.Set(Vector3.back, 0.4);
                    }
                    if (_walkStart > 0)
                    {
                        Vector3 offset = cab.InverseTransformPoint(player.transform.position) - _rideLocal;
                        if (Mathf.Abs(offset.y) > _walkHeight)
                        {
                            _walkHeight = Mathf.Abs(offset.y);
                            _peakTilt = Vector3.Angle(cab.up, Vector3.up);
                        }
                        offset.y = 0;
                        _walkPeak = Mathf.Max(_walkPeak, offset.magnitude);
                        if (_reaction == 0 && offset.magnitude > 0.05f)
                            _reaction = (now - _walkStart) * 1000;
                    }
                }
                if (!File.Exists(prefix + "stopped")) return false;
                _rideSince = now;
                _rideStep = 5;
                return false;
            }
            if (_rideStep == 6)
            {
                if (age < 1) return false;
                if (LocalCabin() != null || !Player.main.IsUnderwater())
                    throw new Exception($"exit did not restore swimming player={Player.main.transform.position:F2} cab={cab.position:F2} inside={LocalCabin()!=null}");
                File.WriteAllText(Path.Combine(dir, "native-exit.txt"), "outside=True underwater=True");
                // Enter() alone sets the interior without playing the hatch
                // animation, leaving the player standing on the roof.
                _rideCab.EnterHatch(Player.main);
                _rideSince = now;
                _rideStep = 7;
                return false;
            }
            if (_rideStep == 7)
            {
                if (age < 4) return false;
                var local = cab.InverseTransformPoint(Player.main.transform.position);
                File.WriteAllText(Path.Combine(dir, "native-reentry.txt"),
                    $"inside={LocalCabin()==_rideCab} underwater={Player.main.IsUnderwater()} local={local:F2}");
                if (LocalCabin() != _rideCab || Player.main.IsUnderwater() || Mathf.Abs(local.y) > 0.75f)
                    throw new Exception("failed hatch reentry " + local);
                _rideCab.Exit(null, true, false, null, null);
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (_rideStep == 8)
            {
                if (age < 1) return false;
                if (!_deathStarted && (LocalCabin() != null || !Player.main.IsUnderwater()))
                    throw new Exception("not swimming before respawn");
                if (death)
                {
                    if (!_deathStarted)
                    {
                        _deathStarted=true;
                        StartCoroutine(ExerciseDeath(dir));
                    }
                    if (_deathFailure!=null) throw new Exception(_deathFailure);
                    if (!_deathReturned) return false;
                }
                else Player.main.MovePlayerToRespawnPoint(false);
                _rideSince = now;
                _rideStep++;
                return false;
            }
            if (_rideStep == 9)
            {
                if (age < 1) return false;
                var local = cab.InverseTransformPoint(Player.main.transform.position);
                float distance = Vector3.Distance(Player.main.transform.position,
                    ((IInteriorSpace)_rideCab).GetRespawnPoint().GetSpawnPosition());
                string resultText = $"inside={LocalCabin()==_rideCab} underwater={Player.main.IsUnderwater()} local={local:F2} distance={distance:F2}";
                File.WriteAllText(Path.Combine(dir, "native-respawn.txt"), resultText);
                if (LocalCabin() != _rideCab || Player.main.IsUnderwater() || Mathf.Abs(local.y) > 0.75f || distance > 2)
                    throw new Exception("respawn " + resultText);
                _rideStep = 0;
                _rideLeg++;
                return false;
            }
            if (_tiltExit)
            {
                if (_exitFrame < 3 && age >= 0.4 + 1.5 * _exitFrame)
                    ScreenCapture.CaptureScreenshot(Path.Combine(dir, $"tilt-{role}-{_exitFrame++}.png"));
                if (age < 5) return false;
            }
            if (age < 3) return false;
            float moved = Vector3.Distance(_rideStart, cab.position);
            float angle = Quaternion.Angle(_rideRotation, cab.rotation);
            float drift = Vector3.Distance(_rideLocal, cab.InverseTransformPoint(Player.main.transform.position));
            bool visible = false;
            bool visibleOutside = false;
            foreach (RemotePlayers.RemotePlayer remote in Peers.Active.Values)
            {
                if (remote.Go != null && remote.Go.activeInHierarchy && !remote.Latest.Pilot
                    && Vector3.Distance(cab.position, remote.Go.transform.position) < 12f
                    && Vector3.Distance(remote.Latest.World, remote.Go.transform.position) < 2f)
                {
                    if (_tiltExit) CaptureModel(dir, "tilt-peer-" + role, remote.Go.transform, true);
                    visible |= remote.Latest.Cabin == UidOf(cab);
                    visibleOutside |= remote.Latest.Cabin == null;
                }
            }
            string result = $"driver={driver} role={role} moved={moved:F2} turn={angle:F2} drift={drift:F2} start={_rideLocal:F2} end={cab.InverseTransformPoint(Player.main.transform.position):F2} inside={LocalCabin()==_rideCab} visible={visible} sawPilot={_sawRemotePilot}";
            if (_nativeRide)
                result += $" native=True reactionMs={_reaction:F1} remoteMotionMs={_remoteReaction:F1} walk={_walkPeak:F2} vertical={_walkHeight:F2} tiltAtPeak={_peakTilt:F1}";
            result += $" visibleOutside={visibleOutside} underwater={Player.main.IsUnderwater()}";
            float reverseMeters = Vector3.Dot(cab.position - _rideStart, _rideRotation * Vector3.back);
            if (_reverseLeg) result += $" reverseMeters={reverseMeters:F2}";
            File.WriteAllText(prefix + "report-" + role + ".txt", result);
            bool badMotion = _nativeRide
                ? moved < 5 || _reaction <= 0 || (!drive && (_remoteReaction <= 0 || _walkPeak < 0.2f || _walkPeak > 4 || _walkHeight > 0.75f))
                : moved < 62 || angle < 15 || (!drive && drift > 0.50f);
            bool exitOk = visible && LocalCabin() == _rideCab;
            if (_tiltExit)
            {
                exitOk = !_rideCab.IsWalkable() && _rideCab.rearConnection.occupied
                    && !_rideCab.underCreatureAttack && !Player.main.inSeatruckPilotingChair
                    && (drive ? visible && LocalCabin() == null && Player.main.IsUnderwater()
                              : visibleOutside && LocalCabin() == _rideCab && !Player.main.IsUnderwater());
            }
            if (!exitOk || badMotion || (!drive && !_sawRemotePilot)
                || (_reverseLeg && reverseMeters < 5f))
                throw new Exception(result);
            if (_nativeRide && !drive && _rideLeg == 0)
            {
                _rideCab.Exit(null, true, false, null, null);
                _rideStep = 6;
                _rideSince = now;
                return false;
            }
            if (_rideLeg + 1 == _rideLegs && drive)
            {
                string F(float value) => value.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                Vector3 p = cab.position;
                Quaternion q = cab.rotation;
                File.WriteAllLines(parked, new[] { UidOf(cab), F(p.x), F(p.y), F(p.z), F(q.x), F(q.y), F(q.z), F(q.w) });
            }
            _rideStep = 0;
            return ++_rideLeg == _rideLegs;
        }
    }
}
#endif
