"""Tests of the mirrored-skills check (TASK-224) that need no network: python -m unittest discover -s .github/scripts"""
import json
import os
import unittest

import lifecycle_skills as ls

ITEMS = [
    {"skill": "skills/verify-intent", "counterparts": ["DraCode.KoboldLair/Services/Checks/IntentChecker.cs"], "reviewed": "a" * 40},
    {"skill": "skills/domain", "counterparts": ["DraCode.KoboldLair/Services/ProjectConventions.cs"], "reviewed": "b" * 40},
]


class RenderTests(unittest.TestCase):
    def test_nothing_unreviewed_means_no_issue(self):
        self.assertIsNone(ls.render("o/r", "main", "c" * 40, [(ITEMS[0], []), (ITEMS[1], [])]))

    def test_a_changed_folder_is_listed_with_its_counterpart_commits_and_compare_link(self):
        commits = [{"sha": "d" * 40, "subject": "TASK-9: verify-intent reads the task's answers", "date": "2026-11-30T10:00:00Z"}]
        body = ls.render("o/r", "main", "c" * 40, [(ITEMS[0], commits), (ITEMS[1], [])])
        self.assertIn("### `skills/verify-intent` → `DraCode.KoboldLair/Services/Checks/IntentChecker.cs`", body)
        self.assertIn("1 commit(s) since `aaaaaaaa`", body)
        self.assertIn(f"https://github.com/o/r/compare/{'a' * 40}...{'c' * 40}", body)
        self.assertIn("- [`dddddddd`](https://github.com/o/r/commit/" + "d" * 40 + ") 2026-11-30 TASK-9: verify-intent reads the task's answers", body)
        self.assertNotIn("skills/domain", body)


class ReviewedTests(unittest.TestCase):
    def test_one_skill_by_folder_or_name_or_all_moves_forward(self):
        mapping = {"items": json.loads(json.dumps(ITEMS))}
        self.assertEqual(ls.mark_reviewed(mapping, "domain", "e" * 40), 1)
        self.assertEqual(mapping["items"][1]["reviewed"], "e" * 40)
        self.assertEqual(mapping["items"][0]["reviewed"], "a" * 40)
        self.assertEqual(ls.mark_reviewed(mapping, "all", "f" * 40), 2)
        self.assertEqual(ls.mark_reviewed(mapping, "nothing", "f" * 40), 0)


class MappingTests(unittest.TestCase):
    def test_the_mapping_names_existing_counterparts_and_full_commits(self):
        mapping = ls.load_mapping()
        root = os.path.join(os.path.dirname(os.path.abspath(ls.__file__)), "..", "..")
        self.assertTrue(mapping["items"])
        for item in mapping["items"]:
            self.assertRegex(item["reviewed"], r"^[0-9a-f]{40}$", item["skill"])
            self.assertTrue(item["skill"].startswith("skills/"), item["skill"])
            for counterpart in item["counterparts"]:
                self.assertTrue(os.path.exists(os.path.join(root, counterpart)), counterpart)


if __name__ == "__main__":
    unittest.main()
