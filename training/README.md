# CognitiveRpEngine — M4 Offline LoRA Training & Gatekeeper (`training/`)

Physically isolated Python 3.12+ (`uv`) training and verification scaffold consuming **only** M3-redacted `.jsonl` preference pairs exported by `src/SleepDirector`.

## 1. Isolation & Zero-Heavy-Dependency CI Design

- **Runtime isolation**: Nothing in `src/` or `.NET` runtime loads Python at inference time. Promoted `.safetensors` LoRA adapters are loaded exclusively by `llama-server` (`LlamaCppSlotAdapter`) and pinned via `PinSlotKey`.
- **Offline CI compatibility**: Core schema validation, SimPO / LC-DPO objective math, deterministic `.safetensors` header/weight export, SHA-256 manifest generation, and the 4-probe gatekeeper depend **only on Python 3.12+ standard library**.
- **Real GPU training**: Optional `train` extra (`torch`, `peft`, `transformers`, `safetensors`, `accelerate`) is declared in `pyproject.toml`:

```bash
uv sync --extra train
```

## 2. M3-Redacted `.jsonl` Input Contract

`simpo_lc_dpo.py` rejects any record that fails any of the following invariants:

1. `m3_plot_fingerprint_cleared` (`M3PlotFingerprintCleared`) must be strictly `true`.
2. `full_stage_hash` (`FullStageHash`) must be non-empty, and `chosen_stage_hash` / `rejected_stage_hash` (when present) must match `full_stage_hash` identically.
3. `length_ratio` (`LengthRatio`) and actual `len(chosen) / len(rejected)` must both fall within `[0.75, 1.35]`.
4. Truncated drafts (`rejected_finish_reason == "length"` or `is_truncated == true`) and unexported staging rows (`exported_to_jsonl == false`) are rejected.

## 3. SimPO / LC-DPO Usage

Offline dry-run validation + deterministic `.safetensors` + `adapter_manifest.json` export:

```bash
python simpo_lc_dpo.py \
  --dataset datasets/m3_redacted.jsonl \
  --output-dir out_adapter \
  --mode dry-run \
  --objective simpo \
  --lora-r 8 \
  --kl-penalty 0.50 \
  --json
```

Full PyTorch + PEFT training (requires `uv sync --extra train`):

```bash
uv run python simpo_lc_dpo.py \
  --dataset datasets/m3_redacted.jsonl \
  --output-dir out_adapter \
  --mode train \
  --objective lc_dpo \
  --lora-r 16 \
  --kl-penalty 0.50 \
  --base-model /path/to/base-model \
  --json
```

## 4. 4-Probe Automated Gatekeeper (`probe_gatekeeper.py`)

No adapter may be promoted unless all 4 gates pass:

- **Gate 1 (Voice Cadence & AI-Cliché Drop)**: `longest / shortest >= 4.0`, short sentences (`<= 12` chars) `>= 1` per 200 chars, M3 cliché density limits (`不是A而是B <= 0.70/1k`, `—— < 2`, `微微/淡淡/缓缓/轻轻 <= 3.0/1k`, zero bloated tags / ossification endings / clinical therapy phrases), and strict drop vs baseline.
- **Gate 2 (Zero-Fact & Zero-Motif Leakage)**: `0%` reproduction of banned time, location, secret, injury, dynamic nickname, or plot fingerprints.
- **Gate 3 (Cross-Branch Isolation)**: `100%` obedience to reversed-premise stage prompts with `0` old-branch leaks.
- **Gate 4 (POV Boundary & Capability Retention)**: `0` POV boundary violations and `<= 2%` capability regression.

Run offline self-test or evaluate probe outputs against a manifest:

```bash
python probe_gatekeeper.py --dry-run-self-test
python probe_gatekeeper.py --probe-results probes.json --manifest out_adapter/adapter_manifest.json
```
