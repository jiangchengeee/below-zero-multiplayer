using System.Globalization;
using UnityEngine;

namespace BelowZeroMultiplayer
{
    internal sealed class PlayerMotion
    {
        private readonly Plugin _host;

        internal PlayerMotion(Plugin host)
        {
            _host = host;
        }

        // 自己的位置：主线程写、网络线程读 → 用锁
        private readonly object _posLock = new object();
        private PlayerPose? _pos;

        private float _logTimer;

        /// <summary>
        /// 给 Net 用：我现在的朝向（度）。
        ///
        /// 平时：用**相机的世界朝向**（= 玩家根节点的 yaw + 相机 local 的 rotationX）。
        /// 以前只用了 rotationX —— 游泳时玩家根节点的 yaw 是 0，看不出问题；
        /// 但从海蛟号驾驶座出来之后，玩家根节点的 yaw 变成了车头朝向
        /// （ExitLockedMode 只把 parent 清掉，没有把朝向改回去），
        /// 这时只用 rotationX 就会整体偏掉（比如“朝右”）。
        /// 驾驶载具时：用玩家 transform 自己的 yaw（= 座位朝向）。
        /// </summary>
        private float ReadMyYaw()
        {
            Player p = Player.main;
            if (p == null)
            {
                return 0f;
            }

            // 驾驶载具（海蛟号 / 海虾号）时，玩家被挂到座位上（localRotation = identity），
            // 第一人称的 rotationX 被 ResetCamera 复位过、只是「视角」不是座位朝向
            // → 这时用玩家 transform 自己的 yaw（= 座位的朝向）。
            if (p.inSeatruckPilotingChair || p.inExosuit || p.currentMountedVehicle != null || p.IsPiloting())
            {
                return p.transform.eulerAngles.y;
            }

            MainCameraControl mcc = MainCameraControl.main;
            if (mcc != null)
            {
                return mcc.rotation.eulerAngles.y;
            }

            return p.transform.eulerAngles.y;
        }

        internal PlayerPose? ReadMyPosition()
        {
            lock (_posLock) return _host.Announced && !Plugin.IsLoadingScene ? _pos : null;
        }

        /// <summary>POS &lt;id&gt; &lt;x&gt; &lt;y&gt; &lt;z&gt;</summary>
        internal void OnPos(NetMessage msg)
        {
            if (msg.Args.Length < 4)
            {
                return;
            }

            int id = msg.IntArg(0);
            float x, y, z;
            if (!float.TryParse(msg.Arg(1), NumberStyles.Float, CultureInfo.InvariantCulture, out x)) return;
            if (!float.TryParse(msg.Arg(2), NumberStyles.Float, CultureInfo.InvariantCulture, out y)) return;
            if (!float.TryParse(msg.Arg(3), NumberStyles.Float, CultureInfo.InvariantCulture, out z)) return;

            float yaw = 0f;
            if (msg.Args.Length >= 5)
            {
                float.TryParse(msg.Arg(4), NumberStyles.Float, CultureInfo.InvariantCulture, out yaw);
            }

            _host.Diagnostics.Record(id);
            if (_host.Connection != null && id == _host.Connection.PlayerId)
            {
                return;   // 自己的不用画
            }

            var sample = new RemotePlayers.IncomingSample
            {
                Id = id,
                Pose = PlayerPose.FromMessage(msg, new Vector3(x, y, z), yaw),
                Time = msg.RecvTime   // 用"收到那一刻"的时间，不是处理时刻
            };
            if (_host.CanShowPlayers) _host.Peers.Enqueue(sample);
            else if (_host.WaitingForHost && _host.Lobby != null && id == _host.Lobby.SessionHostId)
                HostSample = sample;
        }

        internal RemotePlayers.IncomingSample HostSample { get; private set; }

        internal PlayerPose CaptureFirst()
        {
            var first = Plugin.CapturePose(Player.main.transform.position, ReadMyYaw());
            lock (_posLock) _pos = first;
            return first;
        }

        internal void CaptureLocal()
        {
            // 1) 读自己的位置
            Player player = Player.main;
            if (player != null)
            {
                _host.Diagnostics.Inspect(player);
                Vector3 pos = player.transform.position;
                PlayerPose pose = Plugin.CapturePose(pos, ReadMyYaw());
                lock (_posLock) _pos = pose;

                _logTimer += Time.deltaTime;
                if (_logTimer >= 1f)
                {
                    _logTimer = 0f;
                    Plugin.Log.LogInfo($"BZM: pos = ({pos.x:F1}, {pos.y:F1}, {pos.z:F1})  fps={1f / Mathf.Max(Time.smoothDeltaTime, 1e-4f):F0}");
                }
            }
        }

        internal void Clear() { lock (_posLock) _pos = null; }
        internal void ClearHost() => HostSample = default;
    }
}
