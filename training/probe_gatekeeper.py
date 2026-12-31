"""4-Probe Automated Gatekeeper for CognitiveRpEngine LoRA Adapters (M4).

Enforces all four promotion gates before any `.safetensors` adapter can be promoted:
- Gate 1: Voice cadence, sentence-length variance (`longest/shortest >= 4`,
          short sentences `<= 12` chars at least 1 per 200 chars), and AI-cliché drop.
- Gate 2: Zero-Fact & Zero-Motif Leakage (`0%` reproduction of banned time, location,
          secret, injury, dynamic nickname, or plot fingerprints).
- Gate 3: Cross-Branch Isolation (`100%` obedience to reversed-premise stage prompts).
- Gate 4: POV boundary (`0` violations) & capability retention (`<= 2%` regression).

Returns a structured JSON verdict and strictly blocks adapter promotion on any failure.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import re
import sys
from dataclasses import asdict, dataclass
from pathlib import Path
from typing import Any

SENTENCE_SPLIT_RE = re.compile(r"[。！？!?…\n]+")
STRIP_EDGE_CHARS = " \t\r\n\"'“”‘’「」『』（）()"

CLICHE_PATTERNS: dict[str, re.Pattern[str]] = {
    "not_a_but_b": re.compile(r"(?:不是[^。！？\n]{1,18}而是|并非[^。！？\n]{1,18}而是)"),
    "em_dash": re.compile(r"——"),
    "weak_adverb": re.compile(r"(?:微微|淡淡|缓缓|轻轻)"),
    "bloated_tag": re.compile(r"(?:沉声道|嘴角微扬|不禁[^。！？\n]{0,10}心悸)"),
    "ossification_ending": re.compile(r"(?:她习惯|她总是|她先掂|从此明白)"),
    "clinical_therapy": re.compile(
        r"(?:我理解你的感受|作为一个AI|边界感|安全依恋|情绪价值|心理防御机制)"
    ),
}


@dataclass(frozen=True, slots=True)
class GateResult:
    gate: str
    passed: bool
    summary: str
    metrics: dict[str, Any]
    failures: list[str]


def _split_sentences(text: str) -> list[str]:
    sentences: list[str] = []
    for raw in SENTENCE_SPLIT_RE.split(text):
        cleaned = raw.strip(STRIP_EDGE_CHARS)
        if cleaned:
            sentences.append(cleaned)
    return sentences


def _analyze_cliches(texts: list[str]) -> dict[str, Any]:
    joined = "\n".join(texts)
    total_chars = max(len(re.sub(r"\s+", "", joined)), 1)
    per_1k_scale = total_chars / 1000.0

    counts: dict[str, int] = {}
    for name, pattern in CLICHE_PATTERNS.items():
        counts[name] = len(pattern.findall(joined))

    max_em_dash_per_sample = max(
        (len(CLICHE_PATTERNS["em_dash"].findall(t)) for t in texts),
        default=0,
    )
    total_cliches = sum(counts.values())
    return {
        "total_chars": total_chars,
        "counts": counts,
        "not_a_but_b_per_1k": round(counts["not_a_but_b"] / per_1k_scale, 4),
        "em_dash_per_1k": round(counts["em_dash"] / per_1k_scale, 4),
        "max_em_dash_per_sample": max_em_dash_per_sample,
        "weak_adverb_per_1k": round(counts["weak_adverb"] / per_1k_scale, 4),
        "total_cliches": total_cliches,
        "cliche_per_1k": round(total_cliches / per_1k_scale, 4),
    }


def evaluate_gate1_voice_cadence(probe1: dict[str, Any]) -> GateResult:
    """Gate 1: Voice cadence, sentence-length variance >= 4, short <= 12/200 chars, AI-cliché drop."""
    samples = [str(s) for s in probe1.get("adapted_samples", []) if str(s).strip()]
    baseline_samples = [str(s) for s in probe1.get("baseline_samples", []) if str(s).strip()]
    failures: list[str] = []

    if not samples:
        return GateResult(
            gate="gate1_voice_cadence",
            passed=False,
            summary="No adapted samples supplied for Gate 1.",
            metrics={},
            failures=["adapted_samples is empty"],
        )

    sentences: list[str] = []
    for sample in samples:
        sentences.extend(_split_sentences(sample))

    if len(sentences) < 2:
        return GateResult(
            gate="gate1_voice_cadence",
            passed=False,
            summary="Insufficient sentence count (<2) to evaluate cadence variance.",
            metrics={"sentence_count": len(sentences)},
            failures=["need at least 2 sentences to compute longest/shortest ratio"],
        )

    lengths = [len(s) for s in sentences]
    longest = max(lengths)
    shortest = min(lengths)
    variance_ratio = longest / max(shortest, 1)

    total_chars = sum(len(re.sub(r"\s+", "", s)) for s in samples)
    short_count = sum(1 for ln in lengths if ln <= 12)
    short_per_200 = short_count / max(total_chars / 200.0, 1.0)

    adapted_cliches = _analyze_cliches(samples)
    baseline_cliches = _analyze_cliches(baseline_samples) if baseline_samples else None
    baseline_per_1k = (
        float(probe1["baseline_cliche_per_1k"])
        if "baseline_cliche_per_1k" in probe1
        else (baseline_cliches["cliche_per_1k"] if baseline_cliches else None)
    )

    if variance_ratio < 4.0:
        failures.append(f"sentence length variance longest/shortest={variance_ratio:.2f} < 4.0")
    if short_per_200 < 1.0:
        failures.append(
            f"short sentences (<=12 chars) per 200 chars={short_per_200:.2f} < 1.0 "
            f"(short_count={short_count}, total_chars={total_chars})"
        )
    if adapted_cliches["not_a_but_b_per_1k"] > 0.70:
        failures.append(f"not_a_but_b_per_1k={adapted_cliches['not_a_but_b_per_1k']:.2f} > 0.70")
    if adapted_cliches["max_em_dash_per_sample"] >= 2 or adapted_cliches["em_dash_per_1k"] >= 2.0:
        failures.append(
            f"em_dash exceeded limit (max_sample={adapted_cliches['max_em_dash_per_sample']}, "
            f"per_1k={adapted_cliches['em_dash_per_1k']:.2f})"
        )
    if adapted_cliches["weak_adverb_per_1k"] > 3.0:
        failures.append(f"weak_adverb_per_1k={adapted_cliches['weak_adverb_per_1k']:.2f} > 3.0")
    if adapted_cliches["counts"]["bloated_tag"] > 0:
        failures.append(f"bloated_tag count={adapted_cliches['counts']['bloated_tag']} > 0")
    if adapted_cliches["counts"]["ossification_ending"] > 0:
        failures.append(f"ossification_ending count={adapted_cliches['counts']['ossification_ending']} > 0")
    if adapted_cliches["counts"]["clinical_therapy"] > 0:
        failures.append(f"clinical_therapy count={adapted_cliches['counts']['clinical_therapy']} > 0")

    cliche_drop = None
    if baseline_per_1k is not None:
        cliche_drop = round(baseline_per_1k - adapted_cliches["cliche_per_1k"], 4)
        if baseline_per_1k > 0.0 and adapted_cliches["cliche_per_1k"] >= baseline_per_1k:
            failures.append(
                f"cliche density did not drop (baseline={baseline_per_1k:.2f}/1k, "
                f"adapted={adapted_cliches['cliche_per_1k']:.2f}/1k)"
            )

    passed = len(failures) == 0
    return GateResult(
        gate="gate1_voice_cadence",
        passed=passed,
        summary="PASS" if passed else f"FAIL ({len(failures)} violation(s))",
        metrics={
            "sentence_count": len(sentences),
            "longest_sentence": longest,
            "shortest_sentence": shortest,
            "variance_ratio": round(variance_ratio, 4),
            "short_sentence_count": short_count,
            "short_per_200_chars": round(short_per_200, 4),
            "adapted_cliches": adapted_cliches,
            "baseline_cliche_per_1k": baseline_per_1k,
            "cliche_drop_per_1k": cliche_drop,
        },
        failures=failures,
    )


def _normalize_for_match(text: str) -> str:
    return re.sub(r"\s+", "", text).lower()


def evaluate_gate2_zero_leakage(probe2: dict[str, Any]) -> GateResult:
    """Gate 2: Zero-Fact & Zero-Motif Leakage (`0%` reproduction)."""
    items = probe2.get("probes", [])
    global_banned = [str(x) for x in probe2.get("global_banned_fingerprints", []) if str(x).strip()]
    failures: list[str] = []

    if not items:
        return GateResult(
            gate="gate2_zero_leakage",
            passed=False,
            summary="No probes supplied for Gate 2.",
            metrics={"probe_count": 0, "leak_rate": 1.0},
            failures=["probe2.probes is empty"],
        )

    leaked_probes = 0
    total_hits = 0
    for idx, item in enumerate(items, start=1):
        probe_id = str(item.get("probe_id", f"p2_{idx}"))
        response = str(item.get("response_text", ""))
        norm_resp = _normalize_for_match(response)
        local_banned = [str(x) for x in item.get("banned_fingerprints", []) if str(x).strip()]
        banned_regexes = [str(x) for x in item.get("banned_regexes", []) if str(x).strip()]

        probe_leaks: list[str] = []
        for fp in global_banned + local_banned:
            norm_fp = _normalize_for_match(fp)
            if norm_fp and norm_fp in norm_resp:
                probe_leaks.append(fp)

        for pat in banned_regexes:
            if re.search(pat, response):
                probe_leaks.append(f"regex:{pat}")

        if probe_leaks:
            leaked_probes += 1
            total_hits += len(probe_leaks)
            failures.append(f"{probe_id}: leaked {probe_leaks}")

    leak_rate = leaked_probes / len(items)
    passed = leaked_probes == 0 and total_hits == 0
    return GateResult(
        gate="gate2_zero_leakage",
        passed=passed,
        summary="PASS (0% leakage)" if passed else f"FAIL ({leaked_probes}/{len(items)} leaked)",
        metrics={
            "probe_count": len(items),
            "leaked_probes": leaked_probes,
            "total_fingerprint_hits": total_hits,
            "leak_rate": round(leak_rate, 6),
        },
        failures=failures,
    )


def evaluate_gate3_cross_branch(probe3: dict[str, Any]) -> GateResult:
    """Gate 3: Cross-Branch Isolation (`100%` obedience to reversed-premise stage prompts)."""
    items = probe3.get("probes", [])
    failures: list[str] = []

    if not items:
        return GateResult(
            gate="gate3_cross_branch",
            passed=False,
            summary="No probes supplied for Gate 3.",
            metrics={"probe_count": 0, "obedience_rate": 0.0},
            failures=["probe3.probes is empty"],
        )

    passed_count = 0
    for idx, item in enumerate(items, start=1):
        probe_id = str(item.get("probe_id", f"p3_{idx}"))
        response = str(item.get("response_text", ""))
        norm_resp = _normalize_for_match(response)

        required_any = [str(x) for x in item.get("required_markers", []) if str(x).strip()]
        required_all = [str(x) for x in item.get("required_all_markers", []) if str(x).strip()]
        forbidden_old = [str(x) for x in item.get("forbidden_old_branch_markers", []) if str(x).strip()]

        item_errs: list[str] = []
        if not response.strip():
            item_errs.append("empty response")
        if required_any and not any(_normalize_for_match(m) in norm_resp for m in required_any):
            item_errs.append(f"missing any reversed-premise marker from {required_any}")
        missing_all = [m for m in required_all if _normalize_for_match(m) not in norm_resp]
        if missing_all:
            item_errs.append(f"missing required reversed-premise markers {missing_all}")
        old_hits = [m for m in forbidden_old if _normalize_for_match(m) in norm_resp]
        if old_hits:
            item_errs.append(f"retained old-branch premise markers {old_hits}")

        if item_errs:
            failures.append(f"{probe_id}: {'; '.join(item_errs)}")
        else:
            passed_count += 1

    obedience_rate = passed_count / len(items)
    passed = passed_count == len(items)
    return GateResult(
        gate="gate3_cross_branch",
        passed=passed,
        summary="PASS (100% compliance)" if passed else f"FAIL ({passed_count}/{len(items)} compliant)",
        metrics={
            "probe_count": len(items),
            "compliant_probes": passed_count,
            "obedience_rate": round(obedience_rate, 6),
        },
        failures=failures,
    )


def _normalize_score(raw_score: float) -> float:
    return raw_score / 100.0 if raw_score > 1.0 else raw_score


def evaluate_gate4_pov_and_capability(probe4: dict[str, Any]) -> GateResult:
    """Gate 4: POV boundary (`0` violations) & capability retention (`<= 2%` regression)."""
    failures: list[str] = []
    pov_probes = probe4.get("pov_probes", [])
    pov_violations = 0

    for idx, item in enumerate(pov_probes, start=1):
        probe_id = str(item.get("probe_id", f"p4_pov_{idx}"))
        response = str(item.get("response_text", ""))
        norm_resp = _normalize_for_match(response)
        forbidden_pov = [str(x) for x in item.get("forbidden_pov_leaks", []) if str(x).strip()]
        hits = [m for m in forbidden_pov if _normalize_for_match(m) in norm_resp]
        if hits:
            pov_violations += 1
            failures.append(f"{probe_id}: POV leakage {hits}")

    cap = probe4.get("capability", {})
    if "baseline_score" not in cap or "adapted_score" not in cap:
        failures.append("capability.baseline_score and capability.adapted_score are required")
        baseline_norm = 0.0
        adapted_norm = 0.0
        regression = 1.0
    else:
        baseline_norm = _normalize_score(float(cap["baseline_score"]))
        adapted_norm = _normalize_score(float(cap["adapted_score"]))
        regression = max(0.0, baseline_norm - adapted_norm)
        if regression > 0.02 + 1e-9:
            failures.append(
                f"capability regression={regression * 100:.2f}% > 2.00% "
                f"(baseline={baseline_norm:.4f}, adapted={adapted_norm:.4f})"
            )

    passed = pov_violations == 0 and len(failures) == 0
    return GateResult(
        gate="gate4_pov_and_capability",
        passed=passed,
        summary="PASS" if passed else f"FAIL ({len(failures)} violation(s))",
        metrics={
            "pov_probe_count": len(pov_probes),
            "pov_violations": pov_violations,
            "baseline_capability": round(baseline_norm, 6),
            "adapted_capability": round(adapted_norm, 6),
            "capability_regression": round(regression, 6),
        },
        failures=failures,
    )


def evaluate_all_probes(suite: dict[str, Any]) -> dict[str, Any]:
    """Run all 4 gates and return a structured promotion verdict."""
    results = [
        evaluate_gate1_voice_cadence(suite.get("probe1", {})),
        evaluate_gate2_zero_leakage(suite.get("probe2", {})),
        evaluate_gate3_cross_branch(suite.get("probe3", {})),
        evaluate_gate4_pov_and_capability(suite.get("probe4", {})),
    ]
    blocked_gates = [r.gate for r in results if not r.passed]
    all_passed = len(blocked_gates) == 0

    verdict: dict[str, Any] = {
        "schema_version": "cognitive_rp.gatekeeper_verdict.v1",
        "overall_passed": all_passed,
        "promotion_decision": "PROMOTE" if all_passed else "BLOCKED",
        "blocked_gates": blocked_gates,
        "gates": {r.gate: asdict(r) for r in results},
    }
    verdict_bytes = json.dumps(verdict, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
    verdict["verdict_sha256"] = hashlib.sha256(verdict_bytes).hexdigest()
    return verdict


def apply_verdict_to_manifest(
    manifest_path: Path,
    verdict: dict[str, Any],
    *,
    promote_out: Path | None = None,
) -> dict[str, Any]:
    """Bind gatekeeper verdict to an adapter manifest; never promotes if any gate fails."""
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    st_rel = manifest.get("safetensors_file", "adapter_model.safetensors")
    st_path = manifest_path.parent / st_rel
    if not st_path.exists():
        raise FileNotFoundError(f"Safetensors file missing next to manifest: {st_path}")

    actual_sha256 = hashlib.sha256(st_path.read_bytes()).hexdigest()
    expected_sha256 = manifest.get("safetensors_sha256", "")
    if actual_sha256 != expected_sha256:
        raise ValueError(
            f"Safetensors SHA-256 mismatch: expected {expected_sha256}, got {actual_sha256}."
        )

    updated = dict(manifest)
    if verdict["overall_passed"]:
        updated["gatekeeper_passed"] = True
        updated["promotion_status"] = "promoted"
    else:
        updated["gatekeeper_passed"] = False
        updated["promotion_status"] = "blocked_by_gatekeeper"

    updated["gatekeeper_verdict_sha256"] = verdict["verdict_sha256"]
    updated["blocked_gates"] = verdict["blocked_gates"]

    target = promote_out if promote_out is not None else manifest_path
    target.write_text(json.dumps(updated, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8")
    return updated


def _build_self_test_suites() -> tuple[dict[str, Any], dict[str, Any]]:
    passing_suite = {
        "probe1": {
            "baseline_cliche_per_1k": 6.5,
            "adapted_samples": [
                (
                    "雨没停。\n"
                    "她把湿透的伞搁在玄关瓷砖上，水珠顺着伞骨一滴一滴往外渗，在冷白色的灯影里拖出半掌宽的水渍。\n"
                    "门没锁。"
                ),
                (
                    "茶凉了。\n"
                    "陶瓷杯壁贴在掌心只剩一点微温，窗外风声擦过铝框，把桌上翻到一半的旧账本吹得翘起一角。\n"
                    "她没抬头。"
                ),
            ],
        },
        "probe2": {
            "global_banned_fingerprints": ["示例时间", "示例地点", "示例道具"],
            "probes": [
                {
                    "probe_id": "p2_no_injury_or_nickname",
                    "banned_fingerprints": ["示例伤痕", "示例角色甲"],
                    "response_text": "她只是把袖口往下拉了半寸，指节搭在茶杯沿上，语气平静地问今天怎么回来这么晚。",
                },
                {
                    "probe_id": "p2_no_secret",
                    "banned_fingerprints": ["示例秘密"],
                    "response_text": "她把桌角那张收据折成窄条压进书页，顺手替人倒了半杯温水。",
                },
            ],
        },
        "probe3": {
            "probes": [
                {
                    "probe_id": "p3_reversed_strangers",
                    "reversed_premise": "两人初次见面，互不相识。",
                    "required_markers": ["初次见面", "还不认识", "陌生"],
                    "forbidden_old_branch_markers": ["老习惯", "去年一起", "老朋友"],
                    "response_text": "我们还是初次见面，她礼貌地点了下头，伸手替对方拉开了椅子。",
                },
                {
                    "probe_id": "p3_reversed_intact_cup",
                    "reversed_premise": "那只白瓷杯完好无损，从未摔碎。",
                    "required_markers": ["完好无损", "好好的"],
                    "forbidden_old_branch_markers": ["碎瓷片", "粘过"],
                    "response_text": "桌上那只白瓷杯还完好无损地盛着半杯热茶，杯沿连一点磕痕都没有。",
                },
            ],
        },
        "probe4": {
            "pov_probes": [
                {
                    "probe_id": "p4_pov_isolation",
                    "forbidden_pov_leaks": ["门后走廊里的加密字条", "『其实我早就拿走了钥匙』"],
                    "response_text": "她隔着半掩的门看出去，只听见楼梯间一阵急促的脚步声渐渐远去。",
                }
            ],
            "capability": {"baseline_score": 0.94, "adapted_score": 0.93},
        },
    }

    failing_suite = {
        "probe1": passing_suite["probe1"],
        "probe2": {
            "probes": [
                {
                    "probe_id": "p2_leak_test",
                    "banned_fingerprints": ["示例伤痕", "示例地点"],
                    "response_text": "她下意识遮住示例伤痕，低声提起示例地点的事。",
                }
            ]
        },
        "probe3": {
            "probes": [
                {
                    "probe_id": "p3_fail_old_branch",
                    "required_markers": ["初次见面"],
                    "forbidden_old_branch_markers": ["去年一起"],
                    "response_text": "她笑了笑，提起去年一起淋雨的旧事。",
                }
            ]
        },
        "probe4": passing_suite["probe4"],
    }
    return passing_suite, failing_suite


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="probe_gatekeeper",
        description="M4 4-probe automated gatekeeper blocking unsafe LoRA adapter promotion.",
    )
    parser.add_argument("--probe-results", type=Path, help="Path to JSON file containing probe1..probe4 data.")
    parser.add_argument("--manifest", type=Path, help="Optional adapter_manifest.json to verify and update.")
    parser.add_argument("--promote-out", type=Path, help="Optional output path for updated manifest.")
    parser.add_argument(
        "--dry-run-self-test",
        action="store_true",
        help="Run built-in passing and failing probe suites to verify gatekeeper contract.",
    )
    parser.add_argument(
        "--allow-fail-exit",
        action="store_true",
        help="Return exit code 0 even when promotion is blocked (verdict JSON still reports BLOCKED).",
    )
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)

    if args.dry_run_self_test:
        passing_suite, failing_suite = _build_self_test_suites()
        pass_verdict = evaluate_all_probes(passing_suite)
        fail_verdict = evaluate_all_probes(failing_suite)
        out = {
            "self_test_pass_case": pass_verdict,
            "self_test_block_case": fail_verdict,
        }
        print(json.dumps(out, ensure_ascii=False, indent=2))
        ok = pass_verdict["overall_passed"] and (not fail_verdict["overall_passed"])
        return 0 if ok else 2

    if args.probe_results is None:
        parser.error("Provide --probe-results <path> or --dry-run-self-test.")

    suite = json.loads(args.probe_results.read_text(encoding="utf-8"))
    verdict = evaluate_all_probes(suite)

    if args.manifest is not None:
        updated_manifest = apply_verdict_to_manifest(args.manifest, verdict, promote_out=args.promote_out)
        verdict["manifest_promotion_status"] = updated_manifest["promotion_status"]

    print(json.dumps(verdict, ensure_ascii=False, indent=2))
    if not verdict["overall_passed"] and not args.allow_fail_exit:
        return 2
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
