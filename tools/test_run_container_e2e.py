import base64
import tempfile
import unittest
from pathlib import Path
from unittest import mock

import run_container_e2e


def report(role, containers):
    return {
        "ok": True,
        "error": "",
        "room_id": "ROOM",
        "role": role,
        "containers": containers,
    }


class PlatformTests(unittest.TestCase):
    def test_windows_process_follows_steam_relaunch_pid(self):
        log_file = mock.MagicMock()
        process = run_container_e2e.WindowsGameProcess(10, log_file)

        with mock.patch.object(
            run_container_e2e, "list_game_pids", return_value=[20],
        ):
            self.assertIsNone(process.poll())

        self.assertEqual(20, process.pid)

    def test_windows_process_tolerates_steam_relaunch_gap(self):
        with mock.patch.object(
            run_container_e2e.time, "monotonic", return_value=100.0,
        ):
            process = run_container_e2e.WindowsGameProcess(
                10, mock.MagicMock())
        with mock.patch.object(
            run_container_e2e, "list_game_pids", return_value=[],
        ), mock.patch.object(
            run_container_e2e.time, "monotonic", return_value=189.0,
        ):
            self.assertIsNone(process.poll())
        with mock.patch.object(
            run_container_e2e, "list_game_pids", return_value=[],
        ), mock.patch.object(
            run_container_e2e.time, "monotonic", return_value=191.0,
        ):
            self.assertEqual(0, process.poll())

    def test_windows_process_terminates_replacement_pid(self):
        process = run_container_e2e.WindowsGameProcess(10, mock.MagicMock())

        with mock.patch.object(
            run_container_e2e, "list_game_pids", return_value=[20],
        ), mock.patch.object(run_container_e2e.subprocess, "run") as run:
            process.terminate()

        command = run.call_args.args[0]
        self.assertEqual("taskkill", command[0])
        self.assertIn("20", command)

    def test_windows_stop_process_terminates_and_closes_log(self):
        process = mock.MagicMock()
        process.poll.return_value = None
        process.wait.return_value = 0
        log_file = mock.MagicMock()
        process._bzm_log_file = log_file

        with mock.patch.object(run_container_e2e, "IS_WINDOWS", True):
            run_container_e2e.stop_process(process)

        process.terminate.assert_called_once_with()
        process.wait.assert_called_once_with(timeout=8)
        log_file.close.assert_called_once_with()

    def test_new_game_cleanup_removes_only_slots_created_during_test(self):
        with tempfile.TemporaryDirectory() as temp_dir:
            saved = Path(temp_dir)
            (saved / "slot0000").mkdir()
            (saved / "bzm_p123_world").mkdir()
            with mock.patch.object(
                run_container_e2e, "saved_games_dir", return_value=saved,
            ):
                baseline = run_container_e2e.snapshot_new_game_slots(
                    saved)
                self.assertEqual({"slot0000"}, baseline)
                (saved / "slot0001").mkdir()
                self.assertEqual(
                    1,
                    run_container_e2e.cleanup_created_new_game_slots(
                        saved, baseline),
                )
            self.assertTrue((saved / "slot0000").exists())
            self.assertTrue((saved / "bzm_p123_world").exists())
            self.assertFalse((saved / "slot0001").exists())


class ReportComparisonTests(unittest.TestCase):
    def seatruck_reports(self, allow_driver=False):
        topology = (
            "MgpTCUEJbWFpbgktCUIJbWFpbjpBClMJQglzdG9yYWdl"
            "CUEJLQltYWluOkEK"
        )

        def make(role):
            return {
                "ok": True,
                "role": role,
                "action_result": "detach=A->B|attach=A->B"
                if role == "guest" else "",
                "seatruck_topology": topology,
                "seatruck_topology_generation": 3,
                "durable_entities": [
                    {
                        "kind": "vehicle",
                        "uid": "A",
                        "fields": {
                            "class": "seatruck",
                            "x": "1", "y": "2", "z": "3",
                            "qx": "0", "qy": "0", "qz": "0", "qw": "1",
                        },
                    },
                    {
                        "kind": "vehicle",
                        "uid": "B",
                        "fields": {"class": "seatruck"},
                    },
                ],
                "simulation_ownership": [{
                    "entity": "vehicle:A",
                    "player_id": 1,
                    "local": allow_driver and role == "host",
                }],
            }

        return make("host"), make("guest"), make("reopen")

    def test_seatruck_requires_chain_level_pose_authority(self):
        host, guest, reopen = self.seatruck_reports()
        self.assertEqual(
            [],
            run_container_e2e.compare_seatruck_acceptance(
                host, guest, reopen),
        )
        guest["durable_entities"][1]["fields"].update({
            "x": "10", "y": "20", "z": "30",
            "qx": "0", "qy": "0", "qz": "0", "qw": "1",
        })
        errors = run_container_e2e.compare_seatruck_acceptance(
            host, guest, reopen)
        self.assertTrue(any("SeaTruck 模块独立上报" in e for e in errors))

    def test_seatruck_rejects_idle_observer_vehicle_ownership(self):
        host, guest, reopen = self.seatruck_reports(allow_driver=True)
        errors = run_container_e2e.compare_seatruck_acceptance(
            host, guest, reopen)
        self.assertTrue(any("取得了载具模拟权" in e for e in errors))

    def test_spawn_acceptance_allows_nearby_players_on_same_surface(self):
        host = {"player_position": [-176.9, -5.9, -489.1]}
        guest = {"player_position": [-177.4, -5.9, -489.2]}
        reopen = {"player_position": [-176.9, -5.9, -489.1]}
        self.assertEqual(
            [],
            run_container_e2e.compare_spawn_acceptance(
                host, guest, reopen),
        )

    def test_spawn_acceptance_rejects_story_checkpoint_teleport(self):
        host = {"player_position": [-300.5, 18.7, 250.7]}
        guest = {"player_position": [-176.9, -20.7, -489.1]}
        reopen = {"player_position": [-300.5, 16.9, 250.7]}
        errors = run_container_e2e.compare_spawn_acceptance(
            host, guest, reopen)
        self.assertTrue(any("guest 出生点离房主" in error for error in errors))

    def vehicle_entry_reports(self):
        return (
            {
                "ok": True,
                "role": "host",
                "action_result": "uid=truck-1;piloted=1;held=14.2",
                "vehicle_entry_denials": 0,
                "simulation_ownership": [{
                    "entity": "vehicle:truck-1",
                    "player_id": 1,
                    "kind": "exclusive",
                    "local": True,
                }],
            },
            {
                "ok": True,
                "role": "guest",
                "action_result": "uid=truck-1;piloted=0;denials=1",
                "vehicle_entry_denials": 1,
                "simulation_ownership": [{
                    "entity": "vehicle:truck-1",
                    "player_id": 1,
                    "kind": "exclusive",
                    "local": False,
                }],
            },
            {
                "ok": True,
                "role": "reopen",
                "action_result": "",
                "vehicle_entry_denials": 0,
                "simulation_ownership": [],
            },
        )

    def test_vehicle_entry_gate_passes_only_for_sticky_driver(self):
        host, guest, reopen = self.vehicle_entry_reports()
        self.assertEqual(
            [],
            run_container_e2e.compare_vehicle_entry_acceptance(
                host, guest, reopen),
        )

    def test_vehicle_entry_gate_rejects_guest_piloting(self):
        host, guest, reopen = self.vehicle_entry_reports()
        guest["action_result"] = "uid=truck-1;piloted=1;denials=1"
        errors = run_container_e2e.compare_vehicle_entry_acceptance(
            host, guest, reopen)
        self.assertTrue(
            any("被拒绝后仍进入驾驶位" in error for error in errors))

    def test_vehicle_entry_gate_requires_past_transient_ttl(self):
        host, guest, reopen = self.vehicle_entry_reports()
        host["action_result"] = "uid=truck-1;piloted=1;held=12.0"
        errors = run_container_e2e.compare_vehicle_entry_acceptance(
            host, guest, reopen)
        self.assertTrue(
            any("不足 13.5 秒" in error for error in errors))

    def idle_physics_reports(self):
        host = {
            "ok": True,
            "action_result": (
                "seaTruck_idle=0.000|exosuit=exo-1|drop=1.250"
            ),
        }
        guest = {
            "ok": True,
            "durable_entities": [{
                "kind": "vehicle",
                "uid": "exo-1",
                "fields": {"docked": "0"},
            }],
        }
        reopen = {
            "ok": True,
            "durable_entities": [{
                "kind": "vehicle",
                "uid": "exo-1",
                "fields": {"docked": "0"},
            }],
        }
        return host, guest, reopen

    def test_idle_physics_requires_stable_truck_and_sinking_exosuit(self):
        host, guest, reopen = self.idle_physics_reports()
        self.assertEqual(
            [],
            run_container_e2e.compare_idle_physics_acceptance(
                host, guest, reopen),
        )
        host["action_result"] = (
            "seaTruck_idle=0.800|exosuit=exo-1|drop=1.250"
        )
        guest["durable_entities"][0]["fields"]["docked"] = "1"
        errors = run_container_e2e.compare_idle_physics_acceptance(
            host, guest, reopen)
        self.assertTrue(any("静置漂移" in error for error in errors))
        self.assertTrue(any("docked=0" in error for error in errors))

    def test_identical_containers_pass(self):
        containers = [{
            "uid": "box",
            "items": [{"uid": "item", "tech": 10, "slot": ""}],
        }]
        self.assertEqual(
            [],
            run_container_e2e.compare_reports(
                report("host", containers), report("guest", containers)),
        )

    def test_missing_item_is_reported(self):
        host = report("host", [{
            "uid": "box",
            "items": [
                {"uid": "item-a", "tech": 10, "slot": ""},
                {"uid": "item-b", "tech": 11, "slot": ""},
            ],
        }])
        guest = report("guest", [{
            "uid": "box",
            "items": [{"uid": "item-a", "tech": 10, "slot": ""}],
        }])
        errors = run_container_e2e.compare_reports(host, guest)
        self.assertEqual(["容器 box 内容不一致"], errors)

    def test_container_comparison_can_be_isolated_for_seatruck(self):
        host = report("host", [{"uid": "box", "items": []}])
        guest = report("guest", [{
            "uid": "box",
            "items": [{"uid": "water", "tech": 9, "slot": ""}],
        }])
        self.assertEqual(
            ["容器 box 内容不一致"],
            run_container_e2e.compare_reports(host, guest),
        )
        self.assertEqual(
            [],
            run_container_e2e.compare_reports(
                host, guest, compare_containers=False),
        )

    def test_duplicate_uid_is_reported_even_when_dictionary_would_hide_it(self):
        duplicated = [{
            "uid": "box",
            "items": [
                {"uid": "same", "tech": 10, "slot": ""},
                {"uid": "same", "tech": 10, "slot": ""},
            ],
        }]
        errors = run_container_e2e.compare_reports(
            report("host", duplicated), report("guest", duplicated))
        self.assertEqual(
            [
                "host 容器 box 出现重复物品 same",
                "guest 容器 box 出现重复物品 same",
            ],
            errors,
        )

    def test_battery_charge_mismatch_is_reported(self):
        host = report("host", [])
        guest = report("guest", [])
        host["energy"] = [{
            "owner": "vehicle", "index": 0, "battery": "battery",
            "tech": 42, "charge": 0.75,
        }]
        guest["energy"] = [{
            "owner": "vehicle", "index": 0, "battery": "battery",
            "tech": 42, "charge": 0.50,
        }]
        self.assertEqual(
            ["电池槽 vehicle|0 状态不一致"],
            run_container_e2e.compare_reports(host, guest),
        )

    def test_story_collection_mismatch_is_reported(self):
        host = report("host", [])
        guest = report("guest", [])
        host["runtime"] = {"known_tech": {"1": "1", "2": "1"}}
        guest["runtime"] = {"known_tech": {"1": "1"}}
        errors = run_container_e2e.compare_reports(host, guest)
        self.assertIn("剧情集合 known_tech 不一致：host=2 guest=1", errors)

    def test_attack_acceptance_requires_both_guards(self):
        host = {
            "attack_uid": "fish",
            "attack_owner_role": "host",
            "attack_prepare": "owner_started",
            "action_result": "owner=host;prepare=owner_started;damage_probe=100|99",
            "attack_before": "health=100;local_owner=1;allowed_damage=0",
            "attack_after": (
                "health=99;local_owner=1;allowed_damage=1;"
                "blocked_scan=0;blocked_choose=0;blocked_start=0;"
                "blocked_entry=0;blocked_damage=0"
            ),
        }
        guest = {
            "attack_uid": "fish",
            "attack_owner_role": "host",
            "attack_prepare": "follower_blocked",
            "action_result": "owner=host;prepare=follower_blocked;damage_probe=100|100",
            "attack_before": "health=100;local_owner=0;allowed_damage=0",
            "attack_after": (
                "health=100;local_owner=0;allowed_damage=0;"
                "blocked_scan=1;blocked_choose=1;blocked_start=1;"
                "blocked_entry=0;blocked_damage=1"
            ),
        }
        self.assertEqual([], run_container_e2e.compare_attack_acceptance(host, guest))
        bad_guest = dict(guest)
        bad_guest["action_result"] = (
            "owner=host;prepare=follower_blocked;damage_probe=100|99"
        )
        self.assertTrue(
            run_container_e2e.compare_attack_acceptance(host, bad_guest)
        )

    def test_attack_missing_target_requires_safe_degradation_and_restart(self):
        uid = "stalker-1"
        safe = (
            "target_kind=none;target_uid=;target_locked=0;aggression=0"
        )
        host = {
            "action_result": (
                f"uid={uid};source=host;injected=1;released=1;{safe}"
            ),
        }
        guest = {
            "action_result": f"uid={uid};source=guest;owner=guest;{safe}",
        }
        reopen = {
            "durable_entities": [{
                "kind": "creature",
                "uid": uid,
                "fields": {
                    "target_kind": "none",
                    "target_uid": "",
                    "target_locked": "0",
                    "aggression": "0",
                },
            }],
        }
        self.assertEqual(
            [],
            run_container_e2e.compare_attack_missing_acceptance(
                host, guest, reopen),
        )
        reopen["durable_entities"][0]["fields"]["target_locked"] = "1"
        errors = run_container_e2e.compare_attack_missing_acceptance(
            host, guest, reopen)
        self.assertTrue(any("重启后" in error for error in errors))

    def test_machine_complete_requires_exactly_once_material_and_product(self):
        def encoded(techs):
            lines = ["1"]
            for index, tech in enumerate(techs):
                lines.append(f"INV\titem-{index}\t{tech}")
            return base64.urlsafe_b64encode(
                ("\n".join(lines) + "\n").encode()).rstrip(b"=").decode()

        before = encoded([2578, 16])
        after = encoded([4527, 16])
        background = encoded([4527, 16, 4515])
        uid = "basemachine:fabricator:test"
        guest = {
            "action_result": (
                "complete|uid=" + uid
                + "|recipe=CookedArcticPeeper|recipe_id=4527"
                + "|product=CookedArcticPeeper|product_before=0"
                + "|product_amount=1|product_after=1"
                + "|total_before=2|total_after=2"
                + "|ingredients=2578:1:1:0|worlditems=0"
                + "|before_state=" + before + "|after_state=" + after
            ),
            "player_state": background,
            "durable_entities": [],
        }
        host = {
            "action_result": "before_state=" + before,
            "player_state": before,
            "durable_entities": [],
        }
        reopen = {
            "player_state": background,
            "durable_entities": [],
        }
        machine = {
            "kind": "basemachine", "uid": uid,
            "fields": {"kind": "fabricator", "recipe": "-1",
                       "in_progress": "0"},
        }
        for report in (host, guest, reopen):
            report["durable_entities"].append(machine)
        self.assertEqual(
            [],
            run_container_e2e.compare_machine_complete_acceptance(
                host, guest, reopen),
        )
        reopen["player_state"] = after
        self.assertTrue(
            run_container_e2e.compare_machine_complete_acceptance(
                host, guest, reopen)
        )

    def test_machine_conflict_requires_old_owner_to_be_suppressed(self):
        uid = "machine-1"
        entity = f"basemachine:{uid}"

        def machine(progress, in_progress):
            return {
                "kind": "basemachine",
                "uid": uid,
                "fields": {
                    "kind": "fabricator",
                    "recipe": "515",
                    "craft_duration": "12.101563",
                    "progress": str(progress),
                    "in_progress": in_progress,
                    "num_crafted": "1",
                },
            }

        host = {
            "ok": True,
            "action_result": f"preempt={uid}|515|12",
            "machine_blocked_updates": 0,
            "simulation_ownership": [{
                "entity": entity, "local": True,
            }],
            "durable_entities": [machine(1.0, "0")],
        }
        guest = {
            "ok": True,
            "action_result": f"{uid}|515|12",
            "machine_blocked_updates": 12,
            "simulation_ownership": [{
                "entity": entity, "local": False,
            }],
            "durable_entities": [machine(0.2, "1")],
        }
        reopen = {"ok": True, "durable_entities": [machine(1.0, "0")]}
        self.assertEqual(
            [],
            run_container_e2e.compare_machine_takeover_acceptance(
                "persistent-machine-conflict", host, guest, reopen),
        )
        guest["machine_blocked_updates"] = 0
        self.assertTrue(
            run_container_e2e.compare_machine_takeover_acceptance(
                "persistent-machine-conflict", host, guest, reopen),
        )

    def test_machine_takeover_requires_progress_after_owner_disconnect(self):
        uid = "machine-1"
        entity = f"basemachine:{uid}"

        def machine(progress, in_progress):
            return {
                "kind": "basemachine",
                "uid": uid,
                "fields": {
                    "kind": "fabricator",
                    "recipe": "515",
                    "craft_duration": "12.101563",
                    "progress": str(progress),
                    "in_progress": in_progress,
                    "num_crafted": "1",
                },
            }

        guest = {
            "ok": True,
            "action_result": f"{uid}|515|12",
            "simulation_ownership": [{
                "entity": entity, "local": True,
            }],
            "durable_entities": [machine(0.25, "1")],
        }
        host = {
            "ok": True,
            "action_result": f"takeover={uid}|owner=1",
            "simulation_ownership": [{
                "entity": entity, "local": True,
            }],
            "durable_entities": [machine(1.0, "0")],
        }
        reopen = {"ok": True, "durable_entities": [machine(1.0, "0")]}
        self.assertEqual(
            [],
            run_container_e2e.compare_machine_takeover_acceptance(
                "persistent-machine-takeover", host, guest, reopen),
        )
        host["durable_entities"] = [machine(0.3, "1")]
        self.assertTrue(
            run_container_e2e.compare_machine_takeover_acceptance(
                "persistent-machine-takeover", host, guest, reopen),
        )

    def test_conditional_base_acceptance_requires_moonpool_dock_and_containers(self):
        base_uid = "base-1"
        truck_uid = "truck-1"
        topology = "snap"

        def report(action=""):
            return {
                "ok": True,
                "action_result": action,
                "base_geometry": [{
                    "key": base_uid,
                    "shape": [3, 1, 3],
                    "offset": [0, 0, 0],
                    "cells": [
                        [0, 0, 0, 7, 0, 0, False],
                    ],
                }],
                "conditional_audit": {
                    "control_room_bases": [],
                    "docking_bays": 1,
                },
                "durable_entities": [
                    {
                        "kind": "baseruntime",
                        "uid": base_uid,
                        "fields": {
                            "power": "1000",
                            "maxpower": "1000",
                            "health": "1",
                            "hull": "9",
                            "leaking": "0",
                        },
                    },
                    {
                        "kind": "vehicle",
                        "uid": truck_uid,
                        "fields": {
                            "class": "seatruck",
                            "docked": "1",
                            "dock_bay": "bay-1",
                        },
                    },
                ],
                "seatruck_topology": topology,
                "seatruck_topology_groups": 2,
                "container_audit": (
                    [{"kind": "storage_container"}] * 15
                    + [{"kind": "seatruck_storage_module"}] * 15
                ),
            }

        host = report(
            "bay=base:base-1|bay_uid=bay-1|bay_kind=moonpool"
            "|truck=truck-1|after=1"
        )
        guest = report()
        reopen = report()
        self.assertEqual(
            [],
            run_container_e2e.compare_conditional_base_acceptance(
                host, guest, reopen),
        )
        guest["conditional_audit"]["docking_bays"] = 0
        errors = run_container_e2e.compare_conditional_base_acceptance(
            host, guest, reopen)
        self.assertTrue(any("VehicleDockingBay" in error for error in errors))
        guest["conditional_audit"]["docking_bays"] = 1
        guest["durable_entities"][1]["fields"]["docked"] = "0"
        errors = run_container_e2e.compare_conditional_base_acceptance(
            host, guest, reopen)
        self.assertTrue(any("docked=1" in error or "停靠" in error
                            for error in errors))

    def test_control_room_acceptance_requires_geometry_component_and_runtime(self):
        base_uid = "base-control"

        def report():
            return {
                "base_geometry": [{
                    "key": base_uid,
                    "shape": [3, 1, 3],
                    "offset": [0, 0, 0],
                    "cells": [[1, 0, 1, 11, 0, 0, False]],
                }],
                "conditional_audit": {
                    "control_room_bases": [base_uid],
                },
                "durable_entities": [{
                    "kind": "baseruntime",
                    "uid": base_uid,
                    "fields": {
                        "power": "100",
                        "maxpower": "100",
                        "health": "1",
                        "hull": "9",
                        "leaking": "0",
                    },
                }],
            }

        host = report()
        host["action_result"] = (
            f"base={base_uid}|cell=1,0,1|cell_type=11|set=1|control_rooms=1"
        )
        guest = report()
        reopen = report()
        self.assertEqual(
            [],
            run_container_e2e.compare_control_room_acceptance(
                host, guest, reopen),
        )
        reopen["conditional_audit"]["control_room_bases"] = []
        errors = run_container_e2e.compare_control_room_acceptance(
            host, guest, reopen)
        self.assertTrue(any("BaseControlRoom" in error for error in errors))


if __name__ == "__main__":
    unittest.main()
