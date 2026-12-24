import unittest

import world_restart_e2e


class RestoreStateTests(unittest.TestCase):
    def test_reassembles_container_chunks_and_scalar_entities(self):
        state = world_restart_e2e.RestoreState()
        self.assertFalse(state.consume(["WORLD_RESTORE_BEGIN", "world", "5", "3"]))
        state.consume([
            "WORLD_RESTORE_CONTAINER", "world", "5", "box", "0", "2",
            "item-a", "42", "",
        ])
        state.consume([
            "WORLD_RESTORE_CONTAINER", "world", "5", "box", "1", "2",
            "item-b", "43", "Tank",
        ])
        state.consume([
            "WORLD_RESTORE_SET", "world", "5", "time", "cycle", "1", "42.5"])
        state.consume([
            "WORLD_RESTORE_ENERGY", "world", "5", "owner", "0",
            "1", "battery", "44", "0.9",
        ])
        state.consume([
            "WORLD_RESTORE_BASE", "world", "5", "1", "base-a", "payload"])
        state.consume([
            "WORLD_RESTORE_BASE", "world", "5", "0", "base-b"])
        state.consume([
            "WORLD_RESTORE_GHOST", "world", "5", "1", "ghost-a", "payload"])
        state.consume([
            "WORLD_RESTORE_GHOST", "world", "5", "0", "ghost-b"])
        self.assertTrue(state.consume(["WORLD_RESTORE_END", "world", "5"]))

        self.assertEqual(5, state.revision)
        self.assertEqual(
            [("item-a", 42, ""), ("item-b", 43, "Tank")],
            state.container_items("box"),
        )
        self.assertEqual((True, "42.5"), state.runtime["time|cycle"])
        self.assertEqual((True, "battery", 44, 0.9), state.energy["owner|0"])
        self.assertEqual(["payload"], state.bases["base-a"])
        self.assertIsNone(state.bases["base-b"])
        self.assertEqual(["payload"], state.ghosts["ghost-a"])
        self.assertIsNone(state.ghosts["ghost-b"])

    def test_empty_container_has_one_empty_chunk(self):
        state = world_restart_e2e.RestoreState()
        state.consume([
            "WORLD_RESTORE_CONTAINER", "world", "2", "box", "0", "1"])
        self.assertEqual([], state.container_items("box"))


if __name__ == "__main__":
    unittest.main()
