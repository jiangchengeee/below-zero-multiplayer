
namespace BelowZeroMultiplayer
{
    internal sealed class MessageRouter
    {
        private readonly Plugin _host;

        internal MessageRouter(Plugin host)
        {
            _host = host;
        }

        /// <summary>主线程：把收到的消息一条条处理掉。</summary>
        internal void Pump()
        {
            if (_host.Connection == null)
            {
                return;
            }

            NetMessage msg;
            while (_host.Connection.TryRead(out msg)) Dispatch(msg);
        }

        private void Dispatch(NetMessage msg)
        {
            switch (msg.Type)
            {
                case "POS":
                    MotionTiming.Record(MotionTiming.Stage.PosQueue, msg.RecvTime);
                    _host.Positions.OnPos(msg);
                    break;
                case "ANIM":
                    _host.OnAnim(msg);
                    break;
                case "HAND":
                    _host.OnHand(msg);
                    break;
                case "ANIMTRIG":
                    _host.OnAnimTrig(msg);
                    break;
                case "ENT":
                    MotionTiming.Record(MotionTiming.Stage.EntQueue, msg.RecvTime);
                    _host.Motion.OnEnt(msg);
                    break;
                case "VEHH":
                    _host.VehicleState.OnVehHealth(msg);
                    break;
                case "CONT_MOVE":
                case "CONT_TAKE":
                case "CONT_SYNC":
                case "CONT_SYNC_BEGIN":
                case "CONT_SYNC_END":
                case "CONT_EQUIP":
                case "CONT_UNEQUIP":
                    _host.Session.Containers.HandleNetworkMessage(msg);
                    break;
                case "ENERGY_SET":
                case "ENERGY_CLEAR":
                case "ENERGY_SNAPSHOT":
                case "ENERGY_SYNC_BEGIN":
                case "ENERGY_SYNC_END":
                    _host.Session.Energy.HandleNetworkMessage(msg);
                    break;
                case "WORLD_SET":
                case "WORLD_REMOVE":
                    _host.Session.Progress.HandleNetworkMessage(msg);
                    break;
                case "WORLD_RESTORE_CONTAINER":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        string[] args = new string[msg.Args.Length];
                        args[0] = "0";
                        args[1] = msg.Arg(2);
                        args[2] = "persist-" + msg.Arg(1);
                        for (int i = 3; i < args.Length; i++) args[i] = msg.Arg(i);
                        _host.Session.Containers.HandleNetworkMessage(new NetMessage
                        {
                            Type = "CONT_SYNC",
                            Args = args,
                            Session = msg.Session,
                            RecvTime = msg.RecvTime,
                        });
                        // Reliable restore chunks are emitted in index order.
                        if (msg.IntArg(3) + 1 == msg.IntArg(4))
                            _host.Session.Leases.FinishRepair("container:" + msg.Arg(2));
                    }
                    break;
                case "WORLD_RESTORE_SET":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        bool exists = msg.BoolArg(4);
                        NetMessage restored = new NetMessage
                        {
                            Type = exists ? "WORLD_SET" : "WORLD_REMOVE",
                            Args = exists
                                ? new[] { "0", msg.Arg(2), msg.Arg(3), msg.Arg(5) }
                                : new[] { "0", msg.Arg(2), msg.Arg(3) },
                            Session = msg.Session,
                            RecvTime = msg.RecvTime,
                        };
                        _host.Session.Progress.HandleNetworkMessage(restored);
                    }
                    break;
                case "WORLD_RESTORE_ENERGY":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        bool exists = msg.BoolArg(4);
                        NetMessage restored = new NetMessage
                        {
                            Type = exists ? "ENERGY_SET" : "ENERGY_CLEAR",
                            Args = exists
                                ? new[]
                                {
                                    "0", msg.Arg(2), msg.Arg(3), msg.Arg(5),
                                    msg.Arg(6), msg.Arg(7),
                                }
                                : new[] { "0", msg.Arg(2), msg.Arg(3) },
                            Session = msg.Session,
                            RecvTime = msg.RecvTime,
                        };
                        _host.Session.Energy.HandleNetworkMessage(restored);
                    }
                    break;
                case "WORLD_RESTORE_BASE":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        if (msg.BoolArg(2))
                        {
                            string[] args = new string[msg.Args.Length - 2];
                            args[0] = "0";
                            for (int i = 1; i < args.Length; i++)
                                args[i] = msg.Arg(i + 2);
                            _host.Bases.OnBase(new NetMessage
                            {
                                Type = "BASE",
                                Args = args,
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            });
                        }
                        else
                        {
                            _host.Bases.OnBaseGone(new NetMessage
                            {
                                Type = "BASEGONE",
                                Args = new[] { "0", msg.Arg(3) },
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            });
                        }
                    }
                    break;
                case "WORLD_RESTORE_BASE_DELTA":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                        _host.Session.Bases.HandleNetworkMessage(msg);
                    break;
                case "WORLD_RESTORE_ENTITY":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        if (!_host.Session.Topology.HandleNetworkMessage(msg))
                            _host.Session.Entities.HandleNetworkMessage(msg);
                        _host.Session.Leases.FinishRepair(msg.Arg(2) + ":" + msg.Arg(3));
                    }
                    break;
                case "WORLD_RESTORE_PLAYER_STATE":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                        _host.Session.PlayerState.HandleNetworkMessage(msg);
                    break;
                case "WORLD_RESTORE_GHOST":
                    if (_host.Lobby != null && msg.Arg(0) == _host.Lobby.WorldSessionId)
                    {
                        if (msg.BoolArg(2))
                        {
                            string[] args = new string[msg.Args.Length - 2];
                            args[0] = "0";
                            for (int i = 1; i < args.Length; i++)
                                args[i] = msg.Arg(i + 2);
                            _host.Ghosts.OnGhost(new NetMessage
                            {
                                Type = "GHOST",
                                Args = args,
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            });
                        }
                        else
                        {
                            _host.Ghosts.OnGhostGone(new NetMessage
                            {
                                Type = "GHOSTGONE",
                                Args = new[] { "0", msg.Arg(3) },
                                Session = msg.Session,
                                RecvTime = msg.RecvTime,
                            });
                        }
                    }
                    break;
                case "LEASE_GRANTED":
                case "LEASE_DENIED":
                    _host.Session.Leases.HandleNetworkMessage(msg);
                    break;
                case "SIM_GRANTED":
                case "SIM_DENIED":
                case "SIM_CHANGED":
                    _host.Session.Ownership.HandleNetworkMessage(msg);
                    break;
                case "WORLD_ERROR":
                    if (_host.IsPersistentWorldSession && msg.Arg(0) == "repair")
                        _host.Lobby.OnRepairFailed(msg.Arg(1));
                    else if (_host.IsPersistentWorldSession && msg.Args.Length >= 2
                        && msg.Arg(0) != "close" && msg.Arg(1) == "state_write_failed")
                        _host.RequestMaterializedWorldResync("state_write_failed operation=" + msg.Arg(0));
                    break;
                case "BASE":
                    _host.Bases.OnBase(msg);
                    break;
                case "BASE_DELTA":
                    _host.Session.Bases.HandleNetworkMessage(msg);
                    break;
                case "CREATURE_RESULT":
                    _host.Session.Entities.HandleNetworkMessage(msg);
                    break;
                case "ENTITY_FIELDS":
                case "ENTITY_REMOVE":
                    if (!_host.Session.Topology.HandleNetworkMessage(msg))
                        _host.Session.Entities.HandleNetworkMessage(msg);
                    break;
                case "BASEGONE":
                    if (_host.IsPersistentWorldSession)
                        _host.Session.Bases.HandleNetworkMessage(msg);
                    else
                        _host.Bases.OnBaseGone(msg);
                    break;
                case "GHOST":
                    _host.Ghosts.OnGhost(msg);
                    break;
                case "GHOSTGONE":
                    _host.Ghosts.OnGhostGone(msg);
                    break;
                case "BUILDING":
                    _host.OnBuilding(msg);
                    break;
                case "ITEM_PICK":
                    _host.Items.OnItemPick(msg);
                    break;
                case "ITEM_DROP":
                    _host.Items.OnItemDrop(msg);
                    break;
                case "TRUCK_IN":
                    _host.Respawns.OnTruckIn(msg);
                    break;
                case "PSTAT":
                    _host.Vitals.OnPStat(msg);
                    break;
                case "RESPAWN":
                    _host.Respawns.OnRespawn(msg);
                    break;
                case "WELCOME":
                    // Net 已经处理过了（分配 playerId）。
                    // 如果是重连（之前还在房间里）→ 服务器已经把咱们当新人了 →
                    // 清掉本地残留的房间状态，不然 Ctrl+R 打开的是早就没了的旧房间。
                    _host.ResetReplications();
                    if (_host.Lobby != null && _host.Lobby.HasActiveSession)
                    {
                        _host.Lobby.OnReconnected();
                    }
                    break;
                case "PROTOCOL_REJECTED":
                    Plugin.Log.LogError("BZM: 协议握手被拒绝 "
                        + msg.Arg(0) + " client=" + msg.Arg(1)
                        + " server=" + msg.Arg(2));
                    if (_host.Lobby != null) _host.Lobby.ShowProtocolRejected(msg);
                    break;
                default:
                    // 有新人进来 → 清掉上次发的缓存，下一次会把全部参数重发一遍
                    // （不然新来的人只能收到之后变化的参数，看不到当前状态）
                    if (msg.Type == "ROOM_JOINED" || msg.Type == "ROOM_MEMBER" || msg.Type == "ROOM_CREATED")
                    {
                        _host.InvalidateAnimationCache();
                    }
                    if (msg.Type == "ROOM_JOINED")
                    {
                        _host.BeginRoomJoin();
                    }
                    if (msg.Type == "INWORLD")
                    {
                        _host.RequestFullAnimation();
                        _host.Session.PeerEntered(msg.IntArg(0));
                    }

                    // ERROR 和房间相关的消息都交给大厅界面
                    if (_host.Lobby != null)
                    {
                        _host.Lobby.OnServerMessage(msg);
                    }
                    break;
            }
        }
    }
}
