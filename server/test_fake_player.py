import argparse
import unittest

import fake_player


def make_args(**overrides):
    values = dict(
        host="127.0.0.1",
        port=7888,
        room="TEST",
        name="bot",
        identity="",
        cx=0.0,
        cy=0.0,
        cz=0.0,
        radius=1.0,
        scenario="snapshot",
        actions=[],
        duration=1.0,
        settle=0.1,
        timeout=2.0,
        report="",
    )
    values.update(overrides)
    return argparse.Namespace(**values)


class RecordingConnection:
    def __init__(self):
        self.sent = []

    def send(self, typ, *args):
        self.sent.append((typ, list(args)))


class FakePlayerTests(unittest.TestCase):
    def test_collects_chunks_into_complete_snapshot(self):
        player = fake_player.FakePlayer(make_args())
        player.player_id = 2
        player.on_message(["CONT_SYNC_BEGIN", "1", "gen-1"])
        player.on_message([
            "CONT_SYNC", "1", "box", "gen-1", "0", "2",
            "item-a", "10", "",
        ])
        player.on_message([
            "CONT_SYNC", "1", "box", "gen-1", "1", "2",
            "item-b", "11", "Tank",
        ])
        self.assertFalse(player.baseline_ready)

        player.on_message(["CONT_SYNC_END", "1", "gen-1"])

        self.assertTrue(player.baseline_ready)
        self.assertEqual(1, len(player.snapshots))
        self.assertEqual(
            ["item-a", "item-b"],
            [item["item_uid"] for item in player.snapshots[0].items],
        )
        self.assertEqual("Tank", player.snapshots[0].items[1]["slot"])

    def test_move_uses_destination_uid_on_wire(self):
        action = fake_player.parse_action("move", "item,source,42,destination")
        self.assertEqual("CONT_MOVE", action.type)
        self.assertEqual(["item", "destination", "42"], action.args)

    def test_race_action_is_triggered_during_chunks(self):
        action = fake_player.Action("CONT_MOVE", ["item", "dest", "10"])
        player = fake_player.FakePlayer(make_args(scenario="race", actions=[action]))
        player.connection = RecordingConnection()
        player.player_id = 2

        player.on_message(["CONT_SYNC_BEGIN", "1", "gen-1"])
        player.on_message([
            "CONT_SYNC", "1", "box", "gen-1", "0", "2",
            "item", "10", "",
        ])
        self.assertTrue(player.actions_triggered)
        self.assertEqual([("CONT_MOVE", ["item", "dest", "10"])],
                         player.connection.sent)

        player.on_message(["CONT_SYNC_END", "1", "gen-1"])
        player.on_message(["CONT_MOVE", "2", "item", "dest", "10"])
        self.assertTrue(player.race_action_echo_after_end)


if __name__ == "__main__":
    unittest.main()
