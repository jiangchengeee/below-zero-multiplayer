using BelowZeroMultiplayer.WorldState;

namespace BelowZeroMultiplayer
{
    // One set of replication services per plugin instance. Reconnect resets
    // the services in place so existing hooks never hold a stale instance.
    internal sealed class WorldSession
    {
        internal readonly ContainerReplication Containers;
        internal readonly EnergyReplication Energy;
        internal readonly BaseReplication Bases;
        internal readonly DurableEntityReplication Entities;
        internal readonly PlayerStateReplication PlayerState;
        internal readonly WorldRuntimeReplication Progress;
        internal readonly VehicleConstruction Vehicles;
        internal readonly WorldLeaseReplication Leases;
        internal readonly SimulationOwnershipReplication Ownership;
        internal readonly VehicleLocalPhysicsGate Physics;
        internal readonly SeaTruckTopologyReplication Topology;

        internal WorldSession(Plugin host)
        {
            Leases = new WorldLeaseReplication(host);
            Vehicles = new VehicleConstruction(host, Leases);
            Topology =
                new SeaTruckTopologyReplication(host, Leases);
            Ownership = new SimulationOwnershipReplication(host);
            Physics = new VehicleLocalPhysicsGate(host);
            Containers = new ContainerReplication(host, Leases);
            Energy = new EnergyReplication(
                host, Leases);
            Bases = new BaseReplication(host, Leases);
            Entities =
                new DurableEntityReplication(
                    host, Leases, Ownership);
            PlayerState = new PlayerStateReplication(host);
            Progress = new WorldRuntimeReplication(host);
        }

        // Acquire grants and apply topology before simulating motion.
        // Publish private player state only after the shared entity pass.
        internal double Tick(double stage)
        {
            Containers.Update();
            Leases.Update();
            Topology.Update();
            stage = MotionTiming.Record(MotionTiming.Stage.Storage, stage);
            Ownership.Update();
            Physics.Update();
            Vehicles.Update();
            Energy.Update();
            Bases.Update();
            stage = MotionTiming.Record(MotionTiming.Stage.Simulation, stage);
            Entities.Update();
            stage = MotionTiming.Record(MotionTiming.Stage.Durable, stage);
            PlayerState.Update();
            stage = MotionTiming.Record(MotionTiming.Stage.Private, stage);
            Progress.Update();
            stage = MotionTiming.Record(MotionTiming.Stage.Runtime, stage);
            return stage;
        }

        internal void Reset()
        {
            Containers?.ResetSession();
            Vehicles?.ResetSession();
            Leases?.ResetSession();
            Topology?.ResetSession();
            Ownership?.ResetSession();
            Physics?.ResetSession();
            WorldState.Patches.BaseMachineActivity.ResetSession();
            Energy?.ResetSession();
            Bases?.ResetSession();
            Entities?.ResetSession();
            PlayerState?.ResetSession();
            Progress?.ResetSession();
        }

        internal void TakeOver()
        {
            // The previous coordinator's local state was mirrored live. Publish
            // a fresh baseline now that server authority has moved to us.
            if (Containers != null)
                Containers.RequestPublish(0.25f);
            if (Energy != null)
                Energy.RequestPublish(0.25f);
            if (Bases != null)
            {
                Bases.ReportLoadedEntities();
                Bases.ReportEntityCells();
            }
            if (Entities != null)
                Entities.ResetSession();
            if (Progress != null)
                Progress.OnPeerEnteredWorld();
        }

        internal void PeerEntered(int id)
        {
            Containers.OnPeerEnteredWorld();
            Energy.OnPeerEnteredWorld();
            Progress.OnPeerEnteredWorld();
            Ownership.OnPeerEnteredWorld(id);
        }
    }
}
