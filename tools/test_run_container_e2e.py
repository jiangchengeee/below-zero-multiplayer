import unittest

import run_container_e2e


def report(role, containers):
    return {
        "ok": True,
        "error": "",
        "room_id": "ROOM",
        "role": role,
        "containers": containers,
    }


class ReportComparisonTests(unittest.TestCase):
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


if __name__ == "__main__":
    unittest.main()
