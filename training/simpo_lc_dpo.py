"""Offline SimPO / LC-DPO LoRA training scaffold for CognitiveRpEngine (M4).

Consumes ONLY M3-redacted `.jsonl` preference pairs where:
- `m3_plot_fingerprint_cleared` (or `M3PlotFingerprintCleared`) is strictly `True`
- `full_stage_hash` (or `FullStageHash`) is present and consistent across drafts
- `length_ratio` (or `LengthRatio`) is strictly within `[0.75, 1.35]`

Core schema validation, SimPO / LC-DPO objective math, dry-run optimization,
and deterministic `.safetensors` + SHA-256 manifest export use Python 3.12+
standard library only so offline CI can validate contracts without downloading
multi-GB PyTorch wheels.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import math
import struct
import sys
from dataclasses import asdict, dataclass, field
from pathlib import Path
from typing import Any, Literal

LENGTH_RATIO_MIN = 0.75
LENGTH_RATIO_MAX = 1.35
ALLOWED_LORA_RANKS = (8, 16)
MIN_KL_PENALTY = 0.10


class DatasetValidationError(ValueError):
    """Raised when an M3 preference-pair JSONL record violates M4 contracts."""


@dataclass(frozen=True, slots=True)
class PreferencePair:
    pair_id: int | str
    character_id: str
    full_stage_hash: str
    rejected_draft_hash: str
    rejection_source: str
    linter_voice_gain: float
    length_ratio: float
    m3_plot_fingerprint_cleared: bool
    prompt: str
    chosen: str
    rejected: str
    exported_to_jsonl: bool = True


@dataclass(frozen=True, slots=True)
class SimpoLcDpoConfig:
    objective: Literal["simpo", "lc_dpo"] = "simpo"
    lora_r: int = 8
    lora_alpha: int | None = None
    lora_dropout: float = 0.05
    kl_penalty: float = 0.50
    beta: float = 2.0
    gamma: float = 0.50
    alpha_len: float = 0.05
    learning_rate: float = 5e-5
    epochs: int = 1
    max_seq_len: int = 2048
    target_modules: tuple[str, ...] = (
        "q_proj",
        "k_proj",
        "v_proj",
        "o_proj",
        "gate_proj",
        "up_proj",
        "down_proj",
    )

    def __post_init__(self) -> None:
        if self.objective not in ("simpo", "lc_dpo"):
            raise ValueError(f"Unsupported objective '{self.objective}'; expected 'simpo' or 'lc_dpo'.")
        if self.lora_r not in ALLOWED_LORA_RANKS:
            raise ValueError(f"lora_r must be in {ALLOWED_LORA_RANKS}, got {self.lora_r}.")
        if self.kl_penalty < MIN_KL_PENALTY:
            raise ValueError(
                f"High KL penalty required (kl_penalty >= {MIN_KL_PENALTY}), got {self.kl_penalty}."
            )
        if self.beta <= 0.0:
            raise ValueError(f"beta must be positive, got {self.beta}.")
        if self.epochs < 1:
            raise ValueError(f"epochs must be >= 1, got {self.epochs}.")

    @property
    def effective_lora_alpha(self) -> int:
        return self.lora_alpha if self.lora_alpha is not None else self.lora_r * 2


@dataclass(frozen=True, slots=True)
class ObjectiveMetrics:
    objective: str
    total_loss: float
    preference_loss: float
    kl_loss: float
    mean_margin: float
    accuracy: float
    pair_count: int


def _pick(raw: dict[str, Any], *keys: str, default: Any = None) -> Any:
    for key in keys:
        if key in raw:
            return raw[key]
    return default


def _log_sigmoid(x: float) -> float:
    if x >= 0.0:
        return -math.log1p(math.exp(-x))
    return x - math.log1p(math.exp(x))


def validate_preference_record(raw: dict[str, Any], line_no: int = 1) -> PreferencePair:
    """Validate a single M3-redacted JSONL record against all M4 security & quality rules."""
    if not isinstance(raw, dict):
        raise DatasetValidationError(f"Line {line_no}: expected JSON object.")

    cleared = _pick(raw, "m3_plot_fingerprint_cleared", "M3PlotFingerprintCleared")
    if cleared is not True:
        raise DatasetValidationError(
            f"Line {line_no}: M3PlotFingerprintCleared must be boolean True (got {cleared!r})."
        )

    exported = _pick(raw, "exported_to_jsonl", "ExportedToJsonl", default=True)
    if exported is False:
        raise DatasetValidationError(
            f"Line {line_no}: ExportedToJsonl is False; unexported staging rows are forbidden."
        )

    full_stage_hash = _pick(raw, "full_stage_hash", "FullStageHash")
    if not isinstance(full_stage_hash, str) or not full_stage_hash.strip():
        raise DatasetValidationError(f"Line {line_no}: full_stage_hash/FullStageHash must be non-empty.")
    full_stage_hash = full_stage_hash.strip()

    chosen_stage_hash = _pick(raw, "chosen_stage_hash", "ChosenStageHash", "chosen_full_stage_hash")
    rejected_stage_hash = _pick(raw, "rejected_stage_hash", "RejectedStageHash", "rejected_full_stage_hash")
    for label, h_val in (("chosen_stage_hash", chosen_stage_hash), ("rejected_stage_hash", rejected_stage_hash)):
        if h_val is not None and str(h_val).strip() != full_stage_hash:
            raise DatasetValidationError(
                f"Line {line_no}: {label}={h_val!r} does not match full_stage_hash={full_stage_hash!r}."
            )

    finish_reason = _pick(raw, "rejected_finish_reason", "RejectedFinishReason", "finish_reason")
    if isinstance(finish_reason, str) and finish_reason.strip().lower() == "length":
        raise DatasetValidationError(f"Line {line_no}: rejected draft truncated (finish_reason='length').")
    if _pick(raw, "is_truncated", "IsTruncated", default=False) is True:
        raise DatasetValidationError(f"Line {line_no}: truncated drafts are forbidden.")

    prompt = _pick(raw, "prompt", "stage_prompt", "StagePrompt", default="")
    chosen = _pick(raw, "chosen", "chosen_text", "ChosenText", default="")
    rejected = _pick(raw, "rejected", "rejected_text", "RejectedText", default="")
    if not isinstance(prompt, str) or not isinstance(chosen, str) or not isinstance(rejected, str):
        raise DatasetValidationError(f"Line {line_no}: prompt/chosen/rejected must be strings.")
    if not chosen.strip() or not rejected.strip():
        raise DatasetValidationError(f"Line {line_no}: chosen and rejected texts must be non-empty.")

    ratio_raw = _pick(raw, "length_ratio", "LengthRatio")
    if ratio_raw is None or isinstance(ratio_raw, bool) or not isinstance(ratio_raw, (int, float)):
        raise DatasetValidationError(f"Line {line_no}: length_ratio/LengthRatio must be numeric.")
    length_ratio = float(ratio_raw)
    if not math.isfinite(length_ratio) or not (LENGTH_RATIO_MIN <= length_ratio <= LENGTH_RATIO_MAX):
        raise DatasetValidationError(
            f"Line {line_no}: length_ratio={length_ratio} outside [{LENGTH_RATIO_MIN}, {LENGTH_RATIO_MAX}]."
        )

    actual_ratio = len(chosen) / max(len(rejected), 1)
    if not (LENGTH_RATIO_MIN <= actual_ratio <= LENGTH_RATIO_MAX):
        raise DatasetValidationError(
            f"Line {line_no}: actual len(chosen)/len(rejected)={actual_ratio:.4f} "
            f"outside [{LENGTH_RATIO_MIN}, {LENGTH_RATIO_MAX}]."
        )

    pair_id = _pick(raw, "pair_id", "PairId", default=line_no)
    character_id = str(_pick(raw, "character_id", "CharacterId", default="unknown")).strip()
    if not character_id:
        raise DatasetValidationError(f"Line {line_no}: character_id/CharacterId must be non-empty.")

    rejected_draft_hash = str(_pick(raw, "rejected_draft_hash", "RejectedDraftHash", default=""))
    rejection_source = str(_pick(raw, "rejection_source", "RejectionSource", default="Stage1Linter"))
    gain_raw = _pick(raw, "linter_voice_gain", "LinterVoiceGain", default=0.0)
    linter_voice_gain = float(gain_raw) if isinstance(gain_raw, (int, float)) else 0.0

    return PreferencePair(
        pair_id=pair_id,
        character_id=character_id,
        full_stage_hash=full_stage_hash,
        rejected_draft_hash=rejected_draft_hash,
        rejection_source=rejection_source,
        linter_voice_gain=linter_voice_gain,
        length_ratio=length_ratio,
        m3_plot_fingerprint_cleared=True,
        prompt=prompt,
        chosen=chosen,
        rejected=rejected,
        exported_to_jsonl=bool(exported),
    )


def load_and_validate_dataset(dataset_path: Path) -> tuple[list[PreferencePair], str]:
    """Load an M3-redacted `.jsonl` dataset, validate every row, and return (pairs, sha256)."""
    if not dataset_path.exists():
        raise FileNotFoundError(f"Dataset file not found: {dataset_path}")

    raw_bytes = dataset_path.read_bytes()
    dataset_sha256 = hashlib.sha256(raw_bytes).hexdigest()
    pairs: list[PreferencePair] = []

    for idx, line in enumerate(raw_bytes.decode("utf-8").splitlines(), start=1):
        stripped = line.strip()
        if not stripped:
            continue
        try:
            obj = json.loads(stripped)
        except json.JSONDecodeError as exc:
            raise DatasetValidationError(f"Line {idx}: invalid JSON ({exc}).") from exc
        pairs.append(validate_preference_record(obj, line_no=idx))

    if not pairs:
        raise DatasetValidationError("Dataset contains zero valid preference pairs.")
    return pairs, dataset_sha256


def compute_simpo_step(
    chosen_logp: float,
    rejected_logp: float,
    chosen_len: int,
    rejected_len: int,
    *,
    beta: float = 2.0,
    gamma: float = 0.50,
    kl_penalty: float = 0.50,
    ref_chosen_logp: float | None = None,
    ref_rejected_logp: float | None = None,
) -> tuple[float, float, float, float]:
    """Compute length-normalized SimPO preference loss + optional KL anchor term.

    Returns `(total_loss, preference_loss, kl_loss, reward_margin)`.
    """
    len_w = max(chosen_len, 1)
    len_l = max(rejected_len, 1)
    r_w = chosen_logp / len_w
    r_l = rejected_logp / len_l
    margin = beta * (r_w - r_l - gamma)
    pref_loss = -_log_sigmoid(margin)

    kl_loss = 0.0
    if ref_chosen_logp is not None and ref_rejected_logp is not None:
        dw = (chosen_logp - ref_chosen_logp) / len_w
        dl = (rejected_logp - ref_rejected_logp) / len_l
        kl_loss = 0.5 * (dw * dw + dl * dl)

    total_loss = pref_loss + kl_penalty * kl_loss
    return total_loss, pref_loss, kl_loss, (r_w - r_l)


def compute_lc_dpo_step(
    policy_chosen_logp: float,
    policy_rejected_logp: float,
    ref_chosen_logp: float,
    ref_rejected_logp: float,
    chosen_len: int,
    rejected_len: int,
    *,
    beta: float = 0.10,
    alpha_len: float = 0.05,
    kl_penalty: float = 0.50,
) -> tuple[float, float, float, float]:
    """Compute Length-Controlled DPO (LC-DPO) with explicit KL regularization penalty.

    Returns `(total_loss, preference_loss, kl_loss, reward_margin)`.
    """
    len_w = max(chosen_len, 1)
    len_l = max(rejected_len, 1)
    log_ratio_w = policy_chosen_logp - ref_chosen_logp
    log_ratio_l = policy_rejected_logp - ref_rejected_logp
    norm_len_diff = (len_w - len_l) / max(len_w, len_l)

    margin = beta * ((log_ratio_w - log_ratio_l) - alpha_len * norm_len_diff)
    pref_loss = -_log_sigmoid(margin)

    dw = log_ratio_w / len_w
    dl = log_ratio_l / len_l
    kl_loss = 0.5 * (dw * dw + dl * dl)
    total_loss = pref_loss + kl_penalty * kl_loss
    return total_loss, pref_loss, kl_loss, (log_ratio_w - log_ratio_l)


def _deterministic_token_proxy(text: str) -> int:
    # Deterministic proxy token count for offline dry-run verification without HF tokenizer weights.
    cjk_chars = sum(1 for ch in text if "\u4e00" <= ch <= "\u9fff")
    other_chars = len(text) - cjk_chars
    return max(1, math.ceil(cjk_chars * 1.15 + other_chars * 0.45))


def _deterministic_logp_proxy(pair_seed: bytes, text: str, bias: float) -> float:
    digest = hashlib.sha256(pair_seed + text.encode("utf-8")).digest()
    u = int.from_bytes(digest[:4], "little") / 0xFFFFFFFF
    tok_len = _deterministic_token_proxy(text)
    avg_logp = -1.35 + bias + (u - 0.5) * 0.25
    return avg_logp * tok_len


def evaluate_dry_run_objective(
    pairs: list[PreferencePair],
    config: SimpoLcDpoConfig,
    dataset_sha256: str,
) -> ObjectiveMetrics:
    """Evaluate deterministic SimPO / LC-DPO metrics over validated pairs (offline CI safe)."""
    total_sum = 0.0
    pref_sum = 0.0
    kl_sum = 0.0
    margin_sum = 0.0
    correct = 0

    seed_prefix = hashlib.sha256(f"{dataset_sha256}:{config.objective}:{config.lora_r}".encode("utf-8")).digest()

    for idx, pair in enumerate(pairs):
        pair_seed = hashlib.sha256(seed_prefix + f":{idx}:{pair.full_stage_hash}".encode("utf-8")).digest()
        len_w = _deterministic_token_proxy(pair.chosen)
        len_l = _deterministic_token_proxy(pair.rejected)

        gain_bias = max(0.05, min(0.60, 0.20 + pair.linter_voice_gain))
        ref_w = _deterministic_logp_proxy(pair_seed, pair.chosen, bias=-0.05)
        ref_l = _deterministic_logp_proxy(pair_seed, pair.rejected, bias=-0.10)
        pol_w = ref_w + gain_bias * len_w * 0.35
        pol_l = ref_l - gain_bias * len_l * 0.20

        if config.objective == "simpo":
            tot, pref, kl, margin = compute_simpo_step(
                pol_w,
                pol_l,
                len_w,
                len_l,
                beta=config.beta,
                gamma=config.gamma,
                kl_penalty=config.kl_penalty,
                ref_chosen_logp=ref_w,
                ref_rejected_logp=ref_l,
            )
        else:
            tot, pref, kl, margin = compute_lc_dpo_step(
                pol_w,
                pol_l,
                ref_w,
                ref_l,
                len_w,
                len_l,
                beta=config.beta,
                alpha_len=config.alpha_len,
                kl_penalty=config.kl_penalty,
            )

        total_sum += tot
        pref_sum += pref
        kl_sum += kl
        margin_sum += margin
        if margin > 0.0:
            correct += 1

    n = len(pairs)
    return ObjectiveMetrics(
        objective=config.objective,
        total_loss=round(total_sum / n, 6),
        preference_loss=round(pref_sum / n, 6),
        kl_loss=round(kl_sum / n, 6),
        mean_margin=round(margin_sum / n, 6),
        accuracy=round(correct / n, 6),
        pair_count=n,
    )


def write_safetensors_deterministic(
    output_path: Path,
    tensors: dict[str, tuple[tuple[int, ...], list[float]]],
    metadata: dict[str, str],
) -> str:
    """Write a deterministic HuggingFace-compatible `.safetensors` file in pure Python.

    Returns the lowercase SHA-256 hex digest of the written file.
    """
    header: dict[str, Any] = {"__metadata__": {str(k): str(v) for k, v in sorted(metadata.items())}}
    body_chunks: list[bytes] = []
    cursor = 0

    for name in sorted(tensors.keys()):
        shape, values = tensors[name]
        expected_count = 1
        for dim in shape:
            expected_count *= dim
        if len(values) != expected_count:
            raise ValueError(f"Tensor '{name}' shape {shape} expects {expected_count} floats, got {len(values)}.")

        raw = struct.pack(f"<{len(values)}f", *values)
        end = cursor + len(raw)
        header[name] = {
            "dtype": "F32",
            "shape": list(shape),
            "data_offsets": [cursor, end],
        }
        body_chunks.append(raw)
        cursor = end

    header_bytes = json.dumps(header, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode("utf-8")
    prefix = struct.pack("<Q", len(header_bytes))

    output_path.parent.mkdir(parents=True, exist_ok=True)
    blob = prefix + header_bytes + b"".join(body_chunks)
    output_path.write_bytes(blob)
    return hashlib.sha256(blob).hexdigest()


def _build_dry_run_lora_tensors(
    config: SimpoLcDpoConfig,
    dataset_sha256: str,
    hidden_dim: int = 16,
) -> dict[str, tuple[tuple[int, ...], list[float]]]:
    """Generate deterministic LoRA `lora_A` / `lora_B` tensors for offline contract verification."""
    tensors: dict[str, tuple[tuple[int, ...], list[float]]] = {}
    r = config.lora_r
    for module in config.target_modules:
        seed_a = hashlib.sha256(f"{dataset_sha256}:{module}:A:{r}".encode("utf-8")).digest()
        seed_b = hashlib.sha256(f"{dataset_sha256}:{module}:B:{r}".encode("utf-8")).digest()

        vals_a: list[float] = []
        for i in range(r * hidden_dim):
            h = hashlib.sha256(seed_a + i.to_bytes(4, "little")).digest()
            u = (int.from_bytes(h[:4], "little") / 0xFFFFFFFF) - 0.5
            vals_a.append(round(u * 0.04, 6))

        vals_b: list[float] = []
        for i in range(hidden_dim * r):
            h = hashlib.sha256(seed_b + i.to_bytes(4, "little")).digest()
            u = (int.from_bytes(h[:4], "little") / 0xFFFFFFFF) - 0.5
            vals_b.append(round(u * 0.01, 6))

        tensors[f"base_model.model.layers.0.self_attn.{module}.lora_A.weight"] = ((r, hidden_dim), vals_a)
        tensors[f"base_model.model.layers.0.self_attn.{module}.lora_B.weight"] = ((hidden_dim, r), vals_b)
    return tensors


def export_adapter_bundle(
    output_dir: Path,
    config: SimpoLcDpoConfig,
    metrics: ObjectiveMetrics,
    dataset_sha256: str,
    *,
    tensors: dict[str, tuple[tuple[int, ...], list[float]]] | None = None,
    safetensors_override_sha256: str | None = None,
) -> dict[str, Any]:
    """Export `adapter_config.json`, `adapter_model.safetensors`, and `adapter_manifest.json`."""
    output_dir.mkdir(parents=True, exist_ok=True)
    safetensors_path = output_dir / "adapter_model.safetensors"
    config_path = output_dir / "adapter_config.json"
    manifest_path = output_dir / "adapter_manifest.json"

    adapter_cfg = {
        "peft_type": "LORA",
        "task_type": "CAUSAL_LM",
        "r": config.lora_r,
        "lora_alpha": config.effective_lora_alpha,
        "lora_dropout": config.lora_dropout,
        "target_modules": list(config.target_modules),
        "bias": "none",
        "objective": config.objective,
        "kl_penalty": config.kl_penalty,
    }
    cfg_bytes = (json.dumps(adapter_cfg, ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode("utf-8")
    config_path.write_bytes(cfg_bytes)
    cfg_sha256 = hashlib.sha256(cfg_bytes).hexdigest()

    if safetensors_override_sha256 is not None and safetensors_path.exists():
        st_sha256 = safetensors_override_sha256
    else:
        resolved_tensors = tensors if tensors is not None else _build_dry_run_lora_tensors(config, dataset_sha256)
        st_sha256 = write_safetensors_deterministic(
            safetensors_path,
            resolved_tensors,
            metadata={
                "format": "pt",
                "objective": config.objective,
                "lora_r": str(config.lora_r),
                "kl_penalty": f"{config.kl_penalty:.4f}",
                "dataset_sha256": dataset_sha256,
            },
        )

    manifest = {
        "schema_version": "cognitive_rp.adapter_manifest.v1",
        "promotion_status": "pending_gatekeeper",
        "gatekeeper_passed": False,
        "safetensors_file": safetensors_path.name,
        "safetensors_sha256": st_sha256,
        "adapter_config_file": config_path.name,
        "adapter_config_sha256": cfg_sha256,
        "dataset_sha256": dataset_sha256,
        "pair_count": metrics.pair_count,
        "config": asdict(config),
        "training_metrics": asdict(metrics),
    }
    manifest_bytes = (json.dumps(manifest, ensure_ascii=False, sort_keys=True, indent=2) + "\n").encode("utf-8")
    manifest_path.write_bytes(manifest_bytes)
    return manifest


def _run_torch_training(
    pairs: list[PreferencePair],
    config: SimpoLcDpoConfig,
    dataset_sha256: str,
    base_model: str,
    output_dir: Path,
) -> dict[str, Any]:
    """Optional PyTorch/PEFT/Transformers training execution (`uv sync --extra train`)."""
    try:
        import torch
        import torch.nn.functional as F
        from peft import LoraConfig, get_peft_model
        from safetensors.torch import save_file
        from transformers import AutoModelForCausalLM, AutoTokenizer
    except ImportError as exc:
        raise RuntimeError(
            "PyTorch training dependencies not installed. Run `uv sync --extra train` or use `--mode dry-run`."
        ) from exc

    tokenizer = AutoTokenizer.from_pretrained(base_model)
    if tokenizer.pad_token_id is None:
        tokenizer.pad_token = tokenizer.eos_token

    device = "cuda" if torch.cuda.is_available() else "cpu"
    model = AutoModelForCausalLM.from_pretrained(base_model).to(device)
    ref_model = AutoModelForCausalLM.from_pretrained(base_model).to(device)
    ref_model.eval()
    for p in ref_model.parameters():
        p.requires_grad_(False)

    peft_cfg = LoraConfig(
        r=config.lora_r,
        lora_alpha=config.effective_lora_alpha,
        lora_dropout=config.lora_dropout,
        target_modules=list(config.target_modules),
        bias="none",
        task_type="CAUSAL_LM",
    )
    model = get_peft_model(model, peft_cfg)
    model.train()
    optimizer = torch.optim.AdamW(model.parameters(), lr=config.learning_rate)

    def seq_logps(m: Any, prompt_text: str, resp_text: str) -> tuple[Any, int]:
        full = prompt_text + resp_text
        enc_prompt = tokenizer(prompt_text, truncation=True, max_length=config.max_seq_len, return_tensors="pt")
        enc_full = tokenizer(full, truncation=True, max_length=config.max_seq_len, return_tensors="pt").to(device)
        prompt_len = enc_prompt["input_ids"].shape[1]
        out = m(**enc_full)
        logits = out.logits[:, :-1, :]
        labels = enc_full["input_ids"][:, 1:]
        log_probs = F.log_softmax(logits, dim=-1)
        token_logps = torch.gather(log_probs, dim=-1, index=labels.unsqueeze(-1)).squeeze(-1)
        start = max(prompt_len - 1, 0)
        resp_logps = token_logps[:, start:]
        return resp_logps.sum(), max(int(resp_logps.shape[1]), 1)

    total_loss_acc = 0.0
    pref_loss_acc = 0.0
    kl_loss_acc = 0.0
    margin_acc = 0.0
    correct = 0
    steps = 0

    for _ in range(config.epochs):
        for pair in pairs:
            optimizer.zero_grad()
            pol_w, len_w = seq_logps(model, pair.prompt, pair.chosen)
            pol_l, len_l = seq_logps(model, pair.prompt, pair.rejected)
            with torch.no_grad():
                ref_w, _ = seq_logps(ref_model, pair.prompt, pair.chosen)
                ref_l, _ = seq_logps(ref_model, pair.prompt, pair.rejected)

            dw = (pol_w - ref_w) / len_w
            dl = (pol_l - ref_l) / len_l
            kl_loss = 0.5 * (dw * dw + dl * dl)

            if config.objective == "simpo":
                r_w = pol_w / len_w
                r_l = pol_l / len_l
                margin = r_w - r_l
                pref_loss = -F.logsigmoid(config.beta * (margin - config.gamma))
            else:
                log_ratio_w = pol_w - ref_w
                log_ratio_l = pol_l - ref_l
                norm_len_diff = (len_w - len_l) / max(len_w, len_l)
                margin = log_ratio_w - log_ratio_l
                pref_loss = -F.logsigmoid(config.beta * (margin - config.alpha_len * norm_len_diff))

            loss = pref_loss + config.kl_penalty * kl_loss
            loss.backward()
            optimizer.step()

            total_loss_acc += float(loss.detach().cpu())
            pref_loss_acc += float(pref_loss.detach().cpu())
            kl_loss_acc += float(kl_loss.detach().cpu())
            m_val = float(margin.detach().cpu())
            margin_acc += m_val
            if m_val > 0.0:
                correct += 1
            steps += 1

    output_dir.mkdir(parents=True, exist_ok=True)
    lora_state = {k: v.detach().cpu().contiguous() for k, v in model.state_dict().items() if "lora_" in k}
    st_path = output_dir / "adapter_model.safetensors"
    save_file(lora_state, str(st_path), metadata={"format": "pt", "objective": config.objective})
    st_sha256 = hashlib.sha256(st_path.read_bytes()).hexdigest()

    metrics = ObjectiveMetrics(
        objective=config.objective,
        total_loss=round(total_loss_acc / max(steps, 1), 6),
        preference_loss=round(pref_loss_acc / max(steps, 1), 6),
        kl_loss=round(kl_loss_acc / max(steps, 1), 6),
        mean_margin=round(margin_acc / max(steps, 1), 6),
        accuracy=round(correct / max(steps, 1), 6),
        pair_count=len(pairs),
    )
    return export_adapter_bundle(
        output_dir,
        config,
        metrics,
        dataset_sha256,
        safetensors_override_sha256=st_sha256,
    )


def build_arg_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="simpo_lc_dpo",
        description="M4 SimPO / LC-DPO LoRA trainer and M3-redacted JSONL contract validator.",
    )
    parser.add_argument("--dataset", type=Path, required=True, help="Path to M3-redacted `.jsonl` preference pairs.")
    parser.add_argument("--output-dir", type=Path, default=Path("./out_adapter"), help="Adapter output directory.")
    parser.add_argument(
        "--mode",
        choices=("validate", "dry-run", "train"),
        default="dry-run",
        help="`validate`: schema check only; `dry-run`: offline loss + .safetensors export; `train`: PyTorch PEFT.",
    )
    parser.add_argument("--objective", choices=("simpo", "lc_dpo"), default="simpo")
    parser.add_argument("--lora-r", type=int, choices=ALLOWED_LORA_RANKS, default=8)
    parser.add_argument("--kl-penalty", type=float, default=0.50)
    parser.add_argument("--beta", type=float, default=2.0)
    parser.add_argument("--gamma", type=float, default=0.50)
    parser.add_argument("--alpha-len", type=float, default=0.05)
    parser.add_argument("--base-model", type=str, default="", help="HuggingFace model id/path (required for `--mode train`).")
    parser.add_argument("--json", action="store_true", help="Emit structured JSON summary to stdout.")
    return parser


def main(argv: list[str] | None = None) -> int:
    parser = build_arg_parser()
    args = parser.parse_args(argv)

    config = SimpoLcDpoConfig(
        objective=args.objective,
        lora_r=args.lora_r,
        kl_penalty=args.kl_penalty,
        beta=args.beta,
        gamma=args.gamma,
        alpha_len=args.alpha_len,
    )
    pairs, dataset_sha256 = load_and_validate_dataset(args.dataset)

    if args.mode == "validate":
        summary: dict[str, Any] = {
            "status": "validated",
            "pair_count": len(pairs),
            "dataset_sha256": dataset_sha256,
            "objective": config.objective,
            "lora_r": config.lora_r,
            "kl_penalty": config.kl_penalty,
        }
    elif args.mode == "dry-run":
        metrics = evaluate_dry_run_objective(pairs, config, dataset_sha256)
        manifest = export_adapter_bundle(args.output_dir, config, metrics, dataset_sha256)
        summary = {"status": "dry_run_exported", "manifest": manifest}
    else:
        if not args.base_model.strip():
            parser.error("--base-model is required when --mode train is selected.")
        manifest = _run_torch_training(pairs, config, dataset_sha256, args.base_model.strip(), args.output_dir)
        summary = {"status": "trained_exported", "manifest": manifest}

    if args.json:
        print(json.dumps(summary, ensure_ascii=False, indent=2))
    else:
        print(f"[{summary['status']}] pairs={len(pairs)} sha256={dataset_sha256[:12]}...")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
