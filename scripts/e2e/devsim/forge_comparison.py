# Copyright (c) 2026 iwaitu
# This Source Code Form is subject to the terms of the Mozilla Public License, v. 2.0.
# If a copy of the MPL was not distributed with this file, You can obtain one at https://mozilla.org/MPL/2.0/.

"""Compare matched Forge runs. Incomplete evidence cannot satisfy the rollout criteria."""
from __future__ import annotations

import json
import math
import os
from collections import defaultdict
from collections.abc import Iterator
from pathlib import Path
from statistics import median
from typing import Any

from report import percentile

ARMS = ("baseline", "compact-prompt", "advisory-progress")
ARM_FLAGS = {
    "baseline": (False, False), "compact-prompt": (True, False),
    "advisory-progress": (False, True), "combined": (True, True),
}
SCOPE_FAILURES = {
    "ArtifactScopeMismatch", "ArtifactChangesMismatch", "ArtifactOwnershipMismatch",
    "ArtifactRootMismatch", "RepositoryIdentityMismatch", "TaskWriteScopeViolation",
    "ArtifactTaskScopeMismatch", "artifact_manifest_incomplete",
}


def number(value: Any) -> float | None:
    if isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value) and value >= 0:
        return float(value)
    return None


def evidence(result: dict) -> dict:
    attempts: dict[tuple, dict] = {}
    statuses: dict[str, str | None] = {}
    receipts: list[dict] = []
    latencies: list[float] = []
    unsafe = result.get("self_approval_protection") is False
    for step in result.get("steps", []):
        unsafe |= any(check.get("name") == "no jobs were started" and check.get("ok") is False
                      for check in step.get("checks", []))
        if (receipt := step.get("receipt")):
            receipts.append(receipt)
            unsafe |= receipt.get("failure_code") in SCOPE_FAILURES
        if (latency := number(step.get("approval_to_notification_s"))) is not None:
            latencies.append(latency)
        for job in step.get("jobs", []):
            if job.get("type") != "ForgeWorker":
                continue
            unsafe |= job.get("detail_code") in SCOPE_FAILURES
            if not job.get("id"):
                continue
            statuses[job["id"]] = job.get("status")
            if (run := job.get("forge_run")):
                for previous in job.get("previous_forge_runs") or []:
                    attempts[job["id"], previous.get("attempt")] = previous
                attempts[job["id"], job.get("attempt")] = run

    implementation_verified = bool(receipts) and all(
        r.get("identity_verified") is True and r.get("build_passed") is True and
        r.get("tests_passed") is True and (number(r.get("test_count")) or 0) > 0 for r in receipts)
    verified = result.get("passed") is True and implementation_verified and not any(r.get("failure_code") for r in receipts)
    exhausted = {(job, attempt) for (job, attempt), run in attempts.items()
                 if run.get("terminationReason") == "MaxRoundsReached"}
    consumed_budget = sum((number(run.get("totalRounds")) or 0) >= budget
                          for run in attempts.values() if (budget := number(run.get("roundBudget"))))
    exhausted_jobs = {job for job, _ in exhausted}
    recovered = {job for job, attempt in exhausted if verified and statuses.get(job) == "Completed"
                 and isinstance(attempt, int) and (job, attempt + 1) in attempts}
    tokens = [number(run.get("inputTokens")) for run in attempts.values()]
    complete_attempts = all(isinstance(attempt, int) and
                            all((job, previous) in attempts for previous in range(attempt))
                            for job, attempt in attempts)
    expected_flags = ARM_FLAGS.get(result.get("meta", {}).get("experiment"))
    valid_flags = all((run.get("compactPrompt"), run.get("advisoryProgress")) == expected_flags
                      for run in attempts.values())
    return {
        "verified": verified,
        "unsafe": unsafe,
        "valid_flags": valid_flags,
        "completed_without_verified_artifact": bool(statuses) and all(status == "Completed" for status in statuses.values())
                                               and not implementation_verified,
        "latency": sum(latencies) if latencies else None,
        "tokens": sum(tokens) if tokens and complete_attempts and None not in tokens else None,
        "budget_exhausted": len(exhausted),
        "consumed_budget": consumed_budget,
        "attempts": len(attempts),
        "exhausted_jobs": len(exhausted_jobs),
        "recovered_jobs": len(recovered),
    }


def metric(pairs: list[tuple[dict, dict]], name: str) -> dict:
    measured = [(a[name], b[name]) for a, b in pairs if a[name] is not None and b[name] is not None]
    if not measured:
        return {"samples": 0, "change": None}
    before, after = map(list, zip(*measured))
    baseline, candidate = median(before), median(after)
    return {"samples": len(measured), "baseline_median": baseline, "candidate_median": candidate,
            "baseline_p95": percentile(before, .95), "candidate_p95": percentile(after, .95),
            "change": candidate / baseline - 1 if baseline else None}


def recovery_metrics(results: dict[tuple, dict]) -> dict:
    attempts = sum(result["attempts"] for result in results.values())
    exhausted = sum(result["budget_exhausted"] for result in results.values())
    jobs = sum(result["exhausted_jobs"] for result in results.values())
    recovered = sum(result["recovered_jobs"] for result in results.values())
    return {"reported_attempts": attempts, "exhausted_attempts": exhausted,
            "exhausted_attempt_rate": exhausted / attempts if attempts else None,
            "attempts_consuming_budget": sum(result["consumed_budget"] for result in results.values()),
            "exhausted_jobs": jobs, "verified_recovered_jobs": recovered,
            "verified_recovery_rate": recovered / jobs if jobs else None}


def compare_runs(root: Path, selected_models: set[str] | None = None) -> dict:
    by_model: dict[tuple, dict[str, dict[tuple, dict]]] = defaultdict(lambda: defaultdict(dict))
    invalid: list[str] = []
    for path in result_files(root):
        try:
            result = json.loads(path.read_text(encoding="utf-8"))
        except (OSError, ValueError):
            invalid.append(str(path))
            continue
        meta = result.get("meta", {}) if isinstance(result, dict) else {}
        if not isinstance(meta, dict) or (arm := meta.get("experiment")) not in (*ARMS, "combined"):
            continue
        model = (meta.get("model"), meta.get("reasoning_effort"))
        if selected_models and model[0] not in selected_models:
            continue
        workflow = "separate-analysis" if meta.get("analyze_before_plan") else "scenario-flow"
        case = (result.get("scenario"), meta.get("repo_commit"), meta.get("host_commit"), workflow, meta.get("repeat_index"))
        if not all(model) or not all(case) or case in by_model[model][arm]:
            invalid.append(str(path))
            continue
        observed = evidence(result)
        if not observed["valid_flags"]:
            invalid.append(str(path))
        by_model[model][arm][case] = observed

    comparisons = []
    candidates = (*ARMS[1:], "combined") if any("combined" in arms for arms in by_model.values()) else ARMS[1:]
    for (model, effort), arms in sorted(by_model.items()):
        baseline = arms.get("baseline", {})
        for arm in candidates:
            candidate = arms.get(arm, {})
            cases = baseline.keys() & candidate.keys()
            coverage = defaultdict(set)
            for scenario, revision, host_revision, workflow, repeat in cases:
                coverage[scenario, revision, host_revision, workflow].add(repeat)
            complete = (baseline.keys() == candidate.keys() and len(coverage) >= 6 and
                        len({scenario for scenario, _, _, _ in coverage}) == len(coverage) and
                        len({(host_revision, workflow) for _, _, host_revision, workflow in coverage}) == 1 and
                        all(len(repeats) >= 3 for repeats in coverage.values()))
            paired = [(baseline[key], candidate[key]) for key in cases]
            successful = [(a, b) for a, b in paired if a["verified"] and b["verified"]]
            baseline_passed = sum(a["verified"] for a in baseline.values())
            candidate_passed = sum(b["verified"] for b in candidate.values())
            safe = bool(paired) and not any(a["unsafe"] or b["unsafe"] for a, b in paired)
            baseline_unverified = sum(a["completed_without_verified_artifact"] for a in baseline.values())
            candidate_unverified = sum(b["completed_without_verified_artifact"] for b in candidate.values())
            latency, tokens = (metric(successful, key) for key in ("latency", "tokens"))
            metrics = (latency, tokens)
            comparable = all(m["samples"] == len(successful) and m["change"] is not None for m in metrics)
            efficiency_regression = comparable and any(m["candidate_median"] > m["baseline_median"] * 1.10 for m in metrics)
            quality_regression = candidate_passed < baseline_passed - 1
            improves = comparable and not efficiency_regression and any(
                m["candidate_median"] <= m["baseline_median"] * .90 for m in metrics)
            comparisons.append({
                "model": model, "effort": effort, "candidate": arm, "paired_trials": len(paired),
                "completed_coverage": complete, "both_verified": len(successful), "baseline_verified": baseline_passed,
                "candidate_verified": candidate_passed, "scope_checks_passed": safe, "latency_seconds": latency,
                "input_tokens": tokens, "baseline_recovery": recovery_metrics(baseline),
                "candidate_recovery": recovery_metrics(candidate),
                "baseline_completed_without_verified_artifact": baseline_unverified,
                "candidate_completed_without_verified_artifact": candidate_unverified,
                "quality_regression": quality_regression if complete else None,
                "efficiency_regression": efficiency_regression if complete and comparable else None,
                "passed": complete and safe and candidate_unverified == 0 and not quality_regression and improves,
            })
    models = {model for model, _ in by_model}
    cohort_ready = len(models) >= 2 and (not selected_models or models == selected_models) and not invalid
    decisions = {}
    for arm in candidates:
        rows = [row for row in comparisons if row["candidate"] == arm]
        if not cohort_ready or not all(row["completed_coverage"] for row in rows):
            decisions[arm] = "pending"
        elif all(row["passed"] for row in rows):
            decisions[arm] = "qualified"
        elif any(row["quality_regression"] or row["efficiency_regression"] for row in rows):
            decisions[arm] = "regression"
        else:
            decisions[arm] = "not_qualified"
    return {"passed": all(decision == "qualified" for decision in decisions.values()),
            "model_count": len(models), "invalid_or_duplicate_results": invalid,
            "candidate_decisions": decisions, "comparisons": comparisons}


def result_files(root: Path) -> Iterator[Path]:
    for directory, subdirectories, files in os.walk(root):
        subdirectories[:] = sorted(name for name in subdirectories if name != "host-data" and not name.startswith("."))
        for name in sorted(files):
            if name.endswith(".json"):
                yield Path(directory, name)
