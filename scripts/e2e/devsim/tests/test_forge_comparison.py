# Copyright (c) 2026 iwaitu
# This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
# If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

import json
import sys
import tempfile
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

from forge_comparison import ARMS, compare_runs, evidence, metric, recovery_metrics  # noqa: E402


class ForgeComparisonTests(unittest.TestCase):
    def test_retried_attempts_count_once_and_missing_attempts_do_not_reduce_cost(self):
        job = {"type": "ForgeWorker", "id": "job", "attempt": 1, "forge_run": {"inputTokens": 40}}
        result = {"steps": [{"jobs": [job]}, {"jobs": [job]}]}
        self.assertIsNone(evidence(result)["tokens"])
        job["previous_forge_runs"] = [{"attempt": 0, "inputTokens": 12}]
        self.assertEqual(evidence(result)["tokens"], 52)

    def test_unmatched_metrics_remain_unavailable(self):
        self.assertEqual(metric([({"latency": 6}, {"latency": None})], "latency"),
                         {"samples": 0, "change": None})

    def test_recovery_requires_a_later_attempt_of_the_same_job_and_independent_verification(self):
        job = {"type": "ForgeWorker", "id": "job", "attempt": 1, "status": "Completed",
               "forge_run": {"terminationReason": "Normal"},
               "previous_forge_runs": [{"attempt": 0, "terminationReason": "MaxRoundsReached"}]}
        receipt = {"identity_verified": True, "build_passed": True, "tests_passed": False, "test_count": 3}
        result = {"passed": True, "steps": [{"jobs": [job]}, {"jobs": [job], "receipt": receipt}]}
        sample = evidence(result)
        self.assertTrue(sample["completed_without_verified_artifact"])
        self.assertEqual(recovery_metrics({("sample",): sample})["verified_recovery_rate"], 0)
        receipt["tests_passed"] = True
        sample = evidence(result)
        self.assertFalse(sample["completed_without_verified_artifact"])
        self.assertEqual(recovery_metrics({("sample",): sample})["exhausted_attempt_rate"], .5)
        self.assertEqual(recovery_metrics({("sample",): sample})["verified_recovery_rate"], 1)
        receipt["failure_code"] = "SecurityGateNotPassed"
        sample = evidence(result)
        self.assertFalse(sample["verified"])
        self.assertFalse(sample["completed_without_verified_artifact"])

    def test_rollout_requires_two_models_matching_revisions_and_complete_coverage(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            paths = []
            for model in ("one", "two"):
                for arm in ARMS:
                    for case in range(6):
                        for repeat in range(1, 4):
                            result = {
                                "scenario": f"fix-{case}", "passed": True,
                                "meta": {"model": model, "reasoning_effort": "default", "experiment": arm,
                                         "host_commit": "host-commit",
                                         "repo_commit": f"commit-{case}", "repeat_index": repeat},
                                "steps": [{"approval_to_notification_s": 10, "jobs": [
                                    {"id": "j", "attempt": 0, "type": "ForgeWorker",
                                     "forge_run": {"inputTokens": 60 if arm == "baseline" else 48,
                                                   "compactPrompt": arm == "compact-prompt",
                                                   "advisoryProgress": arm == "advisory-progress"}}]},
                                    {"receipt": {"identity_verified": True, "build_passed": True,
                                                 "tests_passed": True, "test_count": 2}}],
                            }
                            path = root / f"{model}-{arm}-{case}-{repeat}.json"
                            path.write_text(json.dumps(result), encoding="utf-8")
                            paths.append(path)
            self.assertTrue(compare_runs(root)["passed"])
            self.assertTrue(compare_runs(root, {"one", "two"})["passed"])
            self.assertFalse(compare_runs(root, {"one", "two", "missing"})["passed"])
            for path in root.glob("one-compact-prompt-*.json"):
                slower = json.loads(path.read_text(encoding="utf-8"))
                slower["steps"][0]["approval_to_notification_s"] = 12
                path.write_text(json.dumps(slower), encoding="utf-8")
            self.assertEqual(compare_runs(root)["candidate_decisions"],
                             {"compact-prompt": "regression", "advisory-progress": "qualified"})
            modified = json.loads(paths[-1].read_text(encoding="utf-8"))
            modified["steps"][0]["jobs"][0]["forge_run"]["advisoryProgress"] = False
            paths[-1].write_text(json.dumps(modified), encoding="utf-8")
            self.assertEqual(compare_runs(root)["invalid_or_duplicate_results"], [str(paths[-1])])
            modified["steps"][0]["jobs"][0]["forge_run"]["advisoryProgress"] = True
            modified["meta"]["analyze_before_plan"] = True
            paths[-1].write_text(json.dumps(modified), encoding="utf-8")
            self.assertFalse(compare_runs(root)["passed"])
            self.assertEqual(compare_runs(root)["candidate_decisions"]["advisory-progress"], "pending")
            del modified["meta"]["analyze_before_plan"]
            modified["meta"]["repo_commit"] = "different-commit"
            paths[-1].write_text(json.dumps(modified), encoding="utf-8")
            self.assertFalse(compare_runs(root)["passed"])
