"""Offline, gated vision retraining cycle for the V5.2 model family.

The cycle is deliberately self-contained and never touches the network:

1. Ingest and de-duplicate local hard-example captures.
2. Validate human-verified YOLO labels, village/battle splits and an independent
   labelled hold-out set.
3. Export a clean training snapshot (hold-out data is never given to the
   trainer).
4. Run a configured local trainer executable.
5. Validate the candidate ONNX model set and measure accuracy and latency on the
   hold-out set against the active baseline.
6. Atomically promote the candidate into an isolated model directory when all
   gates pass, otherwise keep or restore the previous generation.

The published directory mirrors the bundled ``farmbot/assets`` format
(``v5_640.onnx``, ``detail52.onnx``, ``hall_r6.onnx`` and ``vision52.json`` with
an updated ``sha256`` map) and also carries the ``COCFARM_R8_DIR`` overlay files
(``detail_r8.onnx``, ``hall_r8.onnx`` and ``labels.json``).
"""

from __future__ import annotations

import argparse
import ast
import copy
import hashlib
import json
import math
import os
import re
import shlex
import shutil
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from dataclasses import dataclass
from functools import lru_cache
from pathlib import Path
from typing import Any, Callable, Iterable, Sequence
from uuid import uuid4

import cv2
import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[1]
ASSETS_DIR = REPO_ROOT / "farmbot" / "assets"
BUNDLED_CONFIG = ASSETS_DIR / "vision52.json"

MODEL_NAME = "v5_640.onnx"
DETAIL_NAME = "detail52.onnx"
HALL_NAME = "hall_r6.onnx"
CONFIG_NAME = "vision52.json"
DETAIL_R8_NAME = "detail_r8.onnx"
HALL_R8_NAME = "hall_r8.onnx"
LABELS_JSON = "labels.json"
MODEL_SET_FILES = (MODEL_NAME, DETAIL_NAME, HALL_NAME, CONFIG_NAME)

DETECTOR_INPUT_SHAPE = [1, 3, 480, 640]
DETECTOR_OUTPUT_SHAPE = [1, 64, 4800]
CLASSIFIER_INPUT_SUFFIX = [3, 32, 32]
CLASSIFIER_OUTPUT_FEATURES = 36
NUM_DETECTOR_CLASSES = 60
NUM_LEVEL_LABELS = 36
MIN_HOLDOUT_IMAGES = 10
DEFAULT_DEDUP_DISTANCE = 2
DEFAULT_CLUSTER_DISTANCE = 8
CROSS_SPLIT_DISTANCE = 8
MAX_HISTORY = 6
IMAGE_SUFFIXES = (".png", ".jpg", ".jpeg", ".webp")
TRAINER_ENV_VARS = ("FARM_VISION_TRAINER", "FARM_TRAINER", "FARM_TRAIN_CMD")

# Standard V5.2 raw decode settings, matching farmbot/vision52.py.
RAW_DECODE_CUTOFF = 0.12
IOU_THRESHOLD = 0.5


class VisionCycleError(RuntimeError):
    """Raised when the retraining cycle cannot complete safely."""


class ModelValidationError(VisionCycleError):
    """Raised when an ONNX artifact or model set is incompatible."""


# ---------------------------------------------------------------------------
# Small utilities, config and image helpers
# ---------------------------------------------------------------------------


def _sha256_bytes(data: bytes) -> str:
    return hashlib.sha256(data).hexdigest()


def sha256_file(path: Path) -> str:
    return _sha256_bytes(Path(path).read_bytes())


def _atomic_write_text(path: Path, text: str) -> None:
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    tmp_name = None
    try:
        with tempfile.NamedTemporaryFile(
            dir=path.parent, mode="w", encoding="utf-8", delete=False, prefix=path.name + ".", suffix=".tmp"
        ) as out:
            tmp_name = out.name
            out.write(text)
            out.flush()
            os.fsync(out.fileno())
        Path(tmp_name).replace(path)
        tmp_name = None
    finally:
        if tmp_name is not None:
            Path(tmp_name).unlink(missing_ok=True)


def _atomic_write_json(path: Path, data: Any) -> None:
    _atomic_write_text(path, json.dumps(data, indent=2, allow_nan=False) + "\n")


def _dhash(image: np.ndarray, size: int = 8) -> int:
    """Difference hash using the same 9x8 grayscale comparison as prepare_v4."""
    if image is None or not isinstance(image, np.ndarray) or image.size == 0:
        raise ValueError("Cannot hash an empty image")
    gray = image if image.ndim == 2 else cv2.cvtColor(image, cv2.COLOR_BGR2GRAY)
    small = cv2.resize(gray, (size + 1, size), interpolation=cv2.INTER_AREA)
    diff = small[:, 1:] > small[:, :-1]
    bits = 0
    for value in diff.flatten():
        bits = (bits << 1) | int(bool(value))
    return bits


def _hamming(a: int, b: int) -> int:
    return (int(a) ^ int(b)).bit_count()


# Public aliases with descriptive names.
dhash = _dhash
hamming = _hamming


def load_vision_config(path: Path = BUNDLED_CONFIG) -> dict[str, Any]:
    path = Path(path)
    try:
        data = json.loads(path.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise ValueError(f"Cannot read vision52 config {path}: {exc}") from exc
    validate_config(data)
    return data


def validate_config(config: dict[str, Any]) -> None:
    if not isinstance(config, dict):
        raise ValueError("Vision config must be a JSON object")
    classes = config.get("classes")
    if (
        not isinstance(classes, list)
        or len(classes) != NUM_DETECTOR_CLASSES
        or len(set(classes)) != NUM_DETECTOR_CLASSES
        or not all(isinstance(name, str) and name for name in classes)
    ):
        raise ValueError(f"Vision config requires {NUM_DETECTOR_CLASSES} unique class names")
    details = config.get("details")
    if not isinstance(details, dict):
        raise ValueError("Vision config requires details")
    labels = details.get("labels")
    if (
        not isinstance(labels, list)
        or len(labels) != NUM_LEVEL_LABELS
        or len(set(labels)) != NUM_LEVEL_LABELS
        or not all(isinstance(name, str) and name for name in labels)
    ):
        raise ValueError(f"Vision config requires {NUM_LEVEL_LABELS} unique detail labels")
    for key in ("live", "scout"):
        value = config.get(key)
        if isinstance(value, bool) or not isinstance(value, (int, float)) or not 0 < float(value) <= 1:
            raise ValueError(f"Vision config field {key} must be a probability")
    if not isinstance(config.get("policy"), dict):
        raise ValueError("Vision config requires a policy object")
    if not isinstance(config.get("sha256"), dict):
        raise ValueError("Vision config requires a sha256 map")


def _battle_id(info: dict[str, Any]) -> str | None:
    value = info.get("battle_id") if isinstance(info, dict) else None
    if value is None:
        return None
    text = str(value).strip()
    return text or None


def _capture_info(path: Path) -> dict[str, Any]:
    """Read an optional JSON sidecar written by learner.save_example."""
    try:
        data = json.loads(Path(path).with_suffix(".json").read_text(encoding="utf-8-sig"))
    except (OSError, ValueError):
        return {}
    return data if isinstance(data, dict) else {}


def validate_yolo_label(
    text: str, *, num_classes: int = NUM_DETECTOR_CLASSES, source: str = "<label>"
) -> list[tuple[int, float, float, float, float]]:
    """Validate YOLO ``class cx cy w h`` lines for the V5.2 detector."""
    if not isinstance(text, str):
        raise ValueError(f"Invalid label text in {source}")
    boxes: list[tuple[int, float, float, float, float]] = []
    for line_no, line in enumerate(text.splitlines(), 1):
        stripped = line.strip()
        if not stripped:
            continue
        parts = stripped.split()
        if len(parts) != 5:
            raise ValueError(f"Invalid YOLO label in {source}:{line_no}: expected 5 columns")
        if re.fullmatch(r"[0-9]+", parts[0]) is None:
            raise ValueError(f"Invalid class id in {source}:{line_no}")
        class_id = int(parts[0])
        if not 0 <= class_id < num_classes:
            raise ValueError(f"Class id out of range in {source}:{line_no}")
        try:
            values = [float(token) for token in parts[1:]]
        except ValueError as exc:
            raise ValueError(f"Invalid coordinate in {source}:{line_no}") from exc
        if not all(math.isfinite(value) for value in values):
            raise ValueError(f"Non-finite coordinate in {source}:{line_no}")
        cx, cy, width, height = values
        if not (0.0 <= cx <= 1.0 and 0.0 <= cy <= 1.0 and 0.0 < width <= 1.0 and 0.0 < height <= 1.0):
            raise ValueError(f"Invalid normalized box in {source}:{line_no}")
        eps = 1e-6
        if (
            cx - width / 2 < -eps
            or cx + width / 2 > 1 + eps
            or cy - height / 2 < -eps
            or cy + height / 2 > 1 + eps
        ):
            raise ValueError(f"Box falls outside the image in {source}:{line_no}")
        boxes.append((class_id, cx, cy, width, height))
    return boxes


# ---------------------------------------------------------------------------
# Hard-example ingestion and de-duplication
# ---------------------------------------------------------------------------


def _cluster_bases(items: list[tuple[Path, int]], max_dist: int = 8) -> list[list[Path]]:
    """Group near-identical screenshots (same base captured repeatedly)."""
    clusters: list[tuple[int, list[Path]]] = []
    for path, hval in items:
        placed = False
        for rep_h, members in clusters:
            if _hamming(hval, rep_h) <= max_dist:
                members.append(path)
                placed = True
                break
        if not placed:
            clusters.append((hval, [path]))
    return [members for _, members in clusters]


def _group_battles(
    clusters: list[list[Path]], info_for: Callable[[Path], dict[str, Any]]
) -> list[list[Path]]:
    """Merge visual clusters linked by a shared battle id, even across scenes."""
    owners: dict[str, str] = {}
    groups: dict[str, list[Path]] = {}
    for cluster in clusters:
        ids = sorted({bid for p in cluster if (bid := _battle_id(info_for(p)))})
        linked = sorted({owners[key] for key in ids if key in owners})
        key = linked[0] if linked else str(cluster[0])
        members = groups.setdefault(key, [])
        members.extend(cluster)
        for other in linked[1:]:
            members.extend(groups.pop(other))
        if len(linked) > 1:
            for battle, old in list(owners.items()):
                if old in linked:
                    owners[battle] = key
        for battle in ids:
            owners[battle] = key
    return list(groups.values())


def collect_hard_examples(
    folder: Path,
    *,
    dedup_distance: int = DEFAULT_DEDUP_DISTANCE,
    cluster_distance: int = DEFAULT_CLUSTER_DISTANCE,
) -> dict[str, Any]:
    """Collect, de-duplicate and cluster hard-example captures for labelling.

    Reads ``*.png`` (and common image formats) plus optional ``.json`` sidecars
    written by :func:`farmbot.learner.save_example`. Near duplicates within
    ``dedup_distance`` are dropped while still contributing to visual/battle
    clusters so two battles on the same village cannot leak across splits.
    """
    if not 0 <= int(dedup_distance) <= 64:
        raise ValueError("dedup_distance must be between 0 and 64")
    if not 0 <= int(cluster_distance) <= 64:
        raise ValueError("cluster_distance must be between 0 and 64")
    folder = Path(folder).resolve()
    if not folder.is_dir():
        raise FileNotFoundError(f"Hard-example directory not found: {folder}")
    raw_paths = sorted(
        (
            p
            for p in folder.rglob("*")
            if p.is_file() and p.suffix.lower() in IMAGE_SUFFIXES
        ),
        key=lambda p: p.relative_to(folder).as_posix(),
    )
    all_records: list[dict[str, Any]] = []
    kept: list[dict[str, Any]] = []
    kept_hashes: list[int] = []
    unreadable = 0
    near_duplicates = 0
    for path in raw_paths:
        image = cv2.imread(str(path), cv2.IMREAD_COLOR)
        if image is None or image.size == 0:
            unreadable += 1
            continue
        data = path.read_bytes()
        digest = _sha256_bytes(data)
        hval = _dhash(image)
        info = _capture_info(path)
        record = {
            "path": path,
            "sha256": digest,
            "dhash": hval,
            "width": int(image.shape[1]),
            "height": int(image.shape[0]),
            "info": info,
        }
        all_records.append(record)
        if any(_hamming(hval, prev) <= dedup_distance for prev in kept_hashes):
            near_duplicates += 1
            continue
        kept_hashes.append(hval)
        kept.append(record)

    all_frames = [(record["path"], record["dhash"]) for record in all_records]
    visual_clusters = _cluster_bases(all_frames, max_dist=int(cluster_distance))
    info_by_path = {record["path"]: record["info"] for record in all_records}
    sha_by_path = {record["path"]: record["sha256"] for record in all_records}
    groups = _group_battles(visual_clusters, lambda p: info_by_path[p])
    cluster_for: dict[Path, str] = {}
    for group in groups:
        if not group:
            continue
        cluster_id = min(sha_by_path[p] for p in group)
        for path in group:
            cluster_for[path] = cluster_id

    items: list[dict[str, Any]] = []
    for record in kept:
        info = record["info"]
        reasons = info.get("reasons")
        if not isinstance(reasons, list):
            reasons = []
        items.append(
            {
                "image": str(record["path"]),
                "sha256": record["sha256"],
                "dhash": int(record["dhash"]),
                "width": record["width"],
                "height": record["height"],
                "cluster_id": cluster_for.get(record["path"], record["sha256"]),
                "battle_id": _battle_id(info),
                "scene": info.get("scene"),
                "reasons": reasons,
                "stars": info.get("stars"),
                "damage": info.get("damage"),
                "detections": info.get("detections"),
                "kind": info.get("kind"),
            }
        )
    return {
        "source": str(folder),
        "images_scanned": len(raw_paths),
        "readable": len(all_records),
        "unreadable_skipped": unreadable,
        "near_duplicates_skipped": near_duplicates,
        "kept": len(items),
        "village_clusters": len({item["cluster_id"] for item in items}),
        "dedup_distance": int(dedup_distance),
        "cluster_distance": int(cluster_distance),
        "items": items,
    }


# ---------------------------------------------------------------------------
# Verified dataset and hold-out validation
# ---------------------------------------------------------------------------


@dataclass(frozen=True)
class VerifiedItem:
    split: str
    cluster_id: str
    battle_id: str | None
    image: Path
    label: Path
    image_rel: str
    label_rel: str
    sha256: str
    label_sha256: str
    dhash: int
    width: int
    height: int
    boxes: tuple[tuple[int, float, float, float, float], ...]


@dataclass(frozen=True)
class HoldoutSample:
    image: Path
    label: Path
    width: int
    height: int
    sha256: str
    dhash: int
    boxes: tuple[tuple[int, float, float, float, float], ...]
    battle_id: str | None = None
    cluster_id: str | None = None

    def pixel_boxes(self) -> list[tuple[int, tuple[float, float, float, float]]]:
        result = []
        for class_id, cx, cy, width, height in self.boxes:
            result.append(
                (
                    class_id,
                    (
                        (cx - width / 2) * self.width,
                        (cy - height / 2) * self.height,
                        (cx + width / 2) * self.width,
                        (cy + height / 2) * self.height,
                    ),
                )
            )
        return result


@dataclass(frozen=True)
class DatasetSnapshot:
    root: Path
    classes: tuple[str, ...]
    items: tuple[VerifiedItem, ...]
    holdout: tuple[HoldoutSample, ...]
    holdout_dir: Path
    summary: dict[str, Any]


def _resolve_member(root: Path, relative: str, kind: str) -> Path:
    if not isinstance(relative, str) or not relative.strip():
        raise ValueError(f"Manifest item requires a {kind} path")
    candidate = (root / relative).resolve()
    if not candidate.is_relative_to(root):
        raise ValueError(f"{kind} path escapes the dataset directory: {relative}")
    if not candidate.is_file():
        raise ValueError(f"Missing dataset {kind} file: {relative}")
    return candidate


def _decode_label_file(path: Path, *, num_classes: int) -> tuple[str, list[tuple[int, float, float, float, float]]]:
    try:
        raw = path.read_bytes()
        text = raw.decode("utf-8-sig")
    except (OSError, UnicodeDecodeError) as exc:
        raise ValueError(f"Cannot read label file {path}: {exc}") from exc
    return text, validate_yolo_label(text, num_classes=num_classes, source=str(path))


def _validate_holdout(
    holdout_dir: Path,
    *,
    classes: Sequence[str],
    known_hashes: set[str],
    known_visual: Sequence[tuple[int, str]],
    known_battles: set[str],
    known_clusters: set[str],
    min_holdout: int,
) -> list[HoldoutSample]:
    if int(min_holdout) < 1:
        raise ValueError("min_holdout must be at least 1")
    root = Path(holdout_dir).resolve()
    if not root.is_dir():
        raise ValueError(f"Holdout directory not found: {root}")
    image_dir = root
    label_dir = root
    if (root / "images").is_dir():
        image_dir = root / "images"
        if (root / "labels").is_dir():
            label_dir = root / "labels"
    images = sorted(
        (p for p in image_dir.iterdir() if p.is_file() and p.suffix.lower() in IMAGE_SUFFIXES),
        key=lambda p: p.name.lower(),
    )
    if len(images) < int(min_holdout):
        raise ValueError(
            f"Holdout requires at least {int(min_holdout)} independent labelled images "
            f"(found {len(images)})"
        )
    samples: list[HoldoutSample] = []
    seen_hashes: set[str] = set()
    seen_visual: list[int] = []
    seen_battles: set[str] = set()
    seen_clusters: set[str] = set()
    for image_path in images:
        label_path = label_dir / (image_path.stem + ".txt")
        if not label_path.is_file():
            raise ValueError(f"Holdout image {image_path.name} is missing its manual .txt label")
        try:
            image_bytes = image_path.read_bytes()
        except OSError as exc:
            raise ValueError(f"Cannot read holdout image {image_path}: {exc}") from exc
        digest = _sha256_bytes(image_bytes)
        if digest in known_hashes or digest in seen_hashes:
            raise ValueError(f"Duplicate holdout or training image: {image_path.name}")
        image = cv2.imdecode(np.frombuffer(image_bytes, np.uint8), cv2.IMREAD_COLOR)
        if image is None or image.size == 0:
            raise ValueError(f"Cannot decode holdout image: {image_path.name}")
        height, width = image.shape[:2]
        hval = _dhash(image)
        if any(_hamming(hval, prev) <= CROSS_SPLIT_DISTANCE for prev in seen_visual):
            raise ValueError(f"Near-duplicate holdout image: {image_path.name}")
        if any(_hamming(hval, prev) <= CROSS_SPLIT_DISTANCE for prev, _ in known_visual):
            raise ValueError(f"Holdout image duplicates a training image: {image_path.name}")
        info = _capture_info(image_path)
        battle = _battle_id(info)
        cluster_raw = info.get("cluster_id")
        cluster = str(cluster_raw).strip() if cluster_raw not in (None, "") else None
        if battle and (battle in known_battles or battle in seen_battles):
            raise ValueError(f"Holdout shares a battle id with training data: {image_path.name}")
        if cluster and (cluster in known_clusters or cluster in seen_clusters):
            raise ValueError(f"Holdout shares a village cluster with training data: {image_path.name}")
        _, boxes = _decode_label_file(label_path, num_classes=len(classes))
        samples.append(
            HoldoutSample(
                image=image_path.resolve(),
                label=label_path.resolve(),
                width=int(width),
                height=int(height),
                sha256=digest,
                dhash=hval,
                boxes=tuple(boxes),
                battle_id=battle,
                cluster_id=cluster,
            )
        )
        seen_hashes.add(digest)
        seen_visual.append(hval)
        if battle:
            seen_battles.add(battle)
        if cluster:
            seen_clusters.add(cluster)
    if len(samples) < int(min_holdout):
        raise ValueError(
            f"Holdout requires at least {int(min_holdout)} independent labelled images "
            f"(found {len(samples)})"
        )
    return samples


def _default_holdout_dir(root: Path) -> Path | None:
    local = root / "holdout"
    if local.is_dir():
        return local
    default = REPO_ROOT / "screens" / "holdout"
    if default.is_dir():
        return default
    return None


def validate_dataset(
    root: Path,
    *,
    holdout_dir: Path | None = None,
    min_holdout: int = MIN_HOLDOUT_IMAGES,
    expected_classes: Sequence[str] | None = None,
) -> DatasetSnapshot:
    """Validate verified human labels, split isolation and hold-out data.

    Items in ``manifest.json`` are only accepted when ``verified`` is ``True``
    and ``needs_review`` is ``False``; unreviewed items are counted and ignored.
    Verified items must use the V5.2 class list in the exact order from
    ``farmbot/assets/vision52.json``. Hold-out images need manually supplied
    ``.txt`` labels beside each image (or in a matching ``labels`` directory),
    at least ``min_holdout`` independent images, and no duplicate/near-duplicate
    or village/battle overlap with training data.
    """
    root = Path(root).resolve()
    if not root.is_dir():
        raise ValueError(f"Dataset directory not found: {root}")
    if expected_classes is None:
        classes = tuple(load_vision_config(BUNDLED_CONFIG)["classes"])
    else:
        classes = tuple(expected_classes)
        if (
            len(classes) != NUM_DETECTOR_CLASSES
            or len(set(classes)) != NUM_DETECTOR_CLASSES
            or not all(isinstance(name, str) and name for name in classes)
        ):
            raise ValueError(f"Expected {NUM_DETECTOR_CLASSES} unique class names")
    classes_path = root / "classes.txt"
    if not classes_path.is_file():
        raise ValueError(f"Dataset classes.txt not found in {root}")
    try:
        dataset_classes = [line.strip() for line in classes_path.read_text(encoding="utf-8-sig").splitlines() if line.strip()]
    except OSError as exc:
        raise ValueError(f"Cannot read {classes_path}: {exc}") from exc
    if dataset_classes != list(classes):
        raise ValueError("Dataset classes.txt must match the vision52 class list and order exactly")

    manifest_path = root / "manifest.json"
    if not manifest_path.is_file():
        raise ValueError(f"Dataset manifest.json not found in {root}")
    try:
        manifest = json.loads(manifest_path.read_text(encoding="utf-8-sig"))
    except (OSError, ValueError) as exc:
        raise ValueError(f"Invalid manifest.json in {root}: {exc}") from exc
    raw_items = manifest.get("items") if isinstance(manifest, dict) else None
    if not isinstance(raw_items, list):
        raise ValueError("manifest.json requires an 'items' list")

    verified: list[VerifiedItem] = []
    skipped_unverified = 0
    seen_hashes: set[str] = set()
    seen_visual: list[tuple[int, str]] = []
    clusters: dict[str, str] = {}
    battles: dict[str, str] = {}
    for index, item in enumerate(raw_items):
        if not isinstance(item, dict):
            raise ValueError(f"manifest item {index} must be an object")
        if item.get("verified") is not True or item.get("needs_review") is not False:
            skipped_unverified += 1
            continue
        split = item.get("split")
        if split not in ("train", "valid"):
            raise ValueError(f"Verified manifest item {index} has invalid split: {split!r}")
        cluster_id = item.get("cluster_id")
        if not isinstance(cluster_id, str) or not cluster_id.strip():
            raise ValueError(f"Verified manifest item {index} requires a cluster_id")
        cluster_id = cluster_id.strip()
        if cluster_id in clusters and clusters[cluster_id] != split:
            raise ValueError(f"Village cluster {cluster_id!r} is shared across splits")
        clusters[cluster_id] = split
        battle_id = _battle_id(item)
        if battle_id:
            if battle_id in battles and battles[battle_id] != split:
                raise ValueError(f"Battle {battle_id!r} is shared across splits")
            battles[battle_id] = split
        image_rel = item.get("image")
        label_rel = item.get("label")
        image_path = _resolve_member(root, image_rel, "image")
        label_path = _resolve_member(root, label_rel, "label")
        try:
            image_bytes = image_path.read_bytes()
        except OSError as exc:
            raise ValueError(f"Cannot read dataset image {image_rel}: {exc}") from exc
        digest = _sha256_bytes(image_bytes)
        if digest in seen_hashes:
            raise ValueError(f"Duplicate image in dataset: {image_rel}")
        seen_hashes.add(digest)
        image = cv2.imdecode(np.frombuffer(image_bytes, np.uint8), cv2.IMREAD_COLOR)
        if image is None or image.size == 0:
            raise ValueError(f"Cannot decode dataset image: {image_rel}")
        height, width = image.shape[:2]
        hval = _dhash(image)
        for prev_hash, prev_split in seen_visual:
            if prev_split != split and _hamming(hval, prev_hash) <= CROSS_SPLIT_DISTANCE:
                raise ValueError(f"Near-duplicate image shared across splits: {image_rel}")
        seen_visual.append((hval, split))
        label_text, boxes = _decode_label_file(label_path, num_classes=len(classes))
        verified.append(
            VerifiedItem(
                split=split,
                cluster_id=cluster_id,
                battle_id=battle_id,
                image=image_path,
                label=label_path,
                image_rel=str(image_rel),
                label_rel=str(label_rel),
                sha256=digest,
                label_sha256=_sha256_bytes(label_path.read_bytes()),
                dhash=hval,
                width=int(width),
                height=int(height),
                boxes=tuple(boxes),
            )
        )

    present_splits = {item.split for item in verified}
    if present_splits != {"train", "valid"}:
        raise ValueError("Both train and valid splits require verified human labels")

    resolved_holdout = Path(holdout_dir) if holdout_dir is not None else _default_holdout_dir(root)
    if resolved_holdout is None:
        raise ValueError("Holdout directory not provided and screens/holdout does not exist")
    holdouts = _validate_holdout(
        resolved_holdout,
        classes=classes,
        known_hashes=seen_hashes,
        known_visual=seen_visual,
        known_battles=set(battles),
        known_clusters=set(clusters),
        min_holdout=min_holdout,
    )
    summary = {
        "dataset_root": str(root),
        "holdout_dir": str(Path(resolved_holdout).resolve()),
        "train_images": sum(1 for item in verified if item.split == "train"),
        "valid_images": sum(1 for item in verified if item.split == "valid"),
        "verified_total": len(verified),
        "unverified_skipped": skipped_unverified,
        "train_clusters": len({item.cluster_id for item in verified if item.split == "train"}),
        "valid_clusters": len({item.cluster_id for item in verified if item.split == "valid"}),
        "total_clusters": len(clusters),
        "holdout_images": len(holdouts),
        "holdout_boxes": sum(len(sample.boxes) for sample in holdouts),
        "classes": len(classes),
    }
    return DatasetSnapshot(
        root=root,
        classes=classes,
        items=tuple(verified),
        holdout=tuple(holdouts),
        holdout_dir=Path(resolved_holdout).resolve(),
        summary=summary,
    )


def write_training_snapshot(dataset: DatasetSnapshot, dest: Path) -> Path:
    """Write an isolated YOLO train/valid snapshot (hold-out never included).

    Returns the path to the generated ``data.yaml``.
    """
    dest = Path(dest).resolve()
    if dest.exists() and any(dest.iterdir()):
        raise FileExistsError(f"Snapshot directory is not empty: {dest}")
    dest.mkdir(parents=True, exist_ok=True)
    for split in ("train", "valid"):
        (dest / split / "images").mkdir(parents=True, exist_ok=True)
        (dest / split / "labels").mkdir(parents=True, exist_ok=True)
    samples: list[dict[str, Any]] = []
    for item in dataset.items:
        suffix = item.image.suffix.lower()
        if suffix not in IMAGE_SUFFIXES:
            raise ValueError(f"Unsupported image extension: {item.image}")
        try:
            image_bytes = item.image.read_bytes()
            label_bytes = item.label.read_bytes()
        except OSError as exc:
            raise ValueError(f"Cannot copy verified sample {item.image_rel}: {exc}") from exc
        image_name = item.sha256 + suffix
        label_name = item.sha256 + ".txt"
        (dest / item.split / "images" / image_name).write_bytes(image_bytes)
        (dest / item.split / "labels" / label_name).write_bytes(label_bytes)
        samples.append(
            {
                "cluster": item.cluster_id,
                "split": item.split,
                "sha256": item.sha256,
                "label_sha256": item.label_sha256,
                "battle_id": item.battle_id,
            }
        )
    _atomic_write_json(dest / "samples.json", samples)
    (dest / "classes.txt").write_text("\n".join(dataset.classes) + "\n", encoding="utf-8")
    data_yaml = dest / "data.yaml"
    _atomic_write_text(
        data_yaml,
        json.dumps(
            {
                "path": str(dest),
                "train": "train/images",
                "val": "valid/images",
                "names": list(dataset.classes),
            },
            indent=2,
        )
        + "\n",
    )
    return data_yaml


# ---------------------------------------------------------------------------
# ONNX compatibility validation
# ---------------------------------------------------------------------------


def _import_ort():
    try:
        import onnxruntime as ort
    except ImportError as exc:  # pragma: no cover - dependency is in the repo env
        raise VisionCycleError("onnxruntime is required for ONNX validation") from exc
    try:
        ort.disable_telemetry_events()
    except Exception:
        pass
    return ort


def _open_session(path: Path, *, intra_threads: int | None = None):
    ort = _import_ort()
    options = ort.SessionOptions()
    options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
    options.intra_op_num_threads = (
        intra_threads if intra_threads is not None else min(4, os.cpu_count() or 1)
    )
    options.inter_op_num_threads = 1
    return ort.InferenceSession(
        str(path), sess_options=options, providers=["CPUExecutionProvider"]
    )


def _normalize_class_mapping(raw: str, classes: Sequence[str]) -> None:
    try:
        names = ast.literal_eval(raw)
    except (ValueError, SyntaxError):
        try:
            parsed = json.loads(raw)
        except ValueError as exc:
            raise ModelValidationError("ONNX metadata 'names' is not a readable class map") from exc
        if isinstance(parsed, dict):
            try:
                names = {int(key): value for key, value in parsed.items()}
            except (TypeError, ValueError):
                names = parsed
        else:
            names = parsed
    if not isinstance(names, dict):
        raise ModelValidationError("ONNX metadata 'names' must be a mapping")
    normalized: dict[int, Any] = {}
    for key, value in names.items():
        try:
            index = int(key)
        except (TypeError, ValueError) as exc:
            raise ModelValidationError(
                "ONNX metadata 'names' must use integer class ids"
            ) from exc
        normalized[index] = value
    if len(normalized) != len(classes) or normalized != dict(enumerate(classes)):
        raise ModelValidationError(
            "ONNX metadata 'names' does not match the vision52 class list and order"
        )


def validate_detector_onnx(
    path: Path, *, expected_classes: Sequence[str] | None = None
) -> dict[str, Any]:
    """Validate a V5.2 detector ONNX artifact against the bundled format."""
    path = Path(path)
    if not path.is_file():
        raise ModelValidationError(f"Detector ONNX not found: {path}")
    if expected_classes is None:
        expected_classes = load_vision_config(BUNDLED_CONFIG)["classes"]
    classes = list(expected_classes)
    if (
        len(classes) != NUM_DETECTOR_CLASSES
        or len(set(classes)) != NUM_DETECTOR_CLASSES
        or not all(isinstance(name, str) and name for name in classes)
    ):
        raise ModelValidationError(f"Expected {NUM_DETECTOR_CLASSES} unique class names")
    try:
        session = _open_session(path)
    except Exception as exc:
        raise ModelValidationError(f"Cannot load detector ONNX {path.name}: {exc}") from exc
    inputs = session.get_inputs()
    outputs = session.get_outputs()
    if len(inputs) != 1 or len(outputs) != 1:
        raise ModelValidationError("Detector ONNX must have one input and one output")
    inp = inputs[0]
    out = outputs[0]
    if inp.name != "images" or list(inp.shape) != DETECTOR_INPUT_SHAPE:
        raise ModelValidationError(
            f"Detector input must be 'images' with shape {DETECTOR_INPUT_SHAPE}, "
            f"got {inp.name!r} {inp.shape}"
        )
    if list(out.shape) != DETECTOR_OUTPUT_SHAPE:
        raise ModelValidationError(
            f"Detector output must have shape {DETECTOR_OUTPUT_SHAPE}, got {out.shape}"
        )
    metadata = dict(session.get_modelmeta().custom_metadata_map)
    if "names" not in metadata:
        raise ModelValidationError("Detector ONNX metadata is missing 'names'")
    _normalize_class_mapping(metadata["names"], classes)
    if "task" in metadata and metadata["task"] != "detect":
        raise ModelValidationError("Detector ONNX metadata task must be 'detect'")
    if "imgsz" in metadata:
        try:
            imgsz = ast.literal_eval(metadata["imgsz"])
        except (ValueError, SyntaxError) as exc:
            raise ModelValidationError("Detector ONNX metadata 'imgsz' is invalid") from exc
        if not isinstance(imgsz, (list, tuple)) or list(imgsz) != [480, 640]:
            raise ModelValidationError(f"Detector ONNX metadata imgsz must be [480, 640], got {imgsz!r}")
    try:
        prediction = session.run(
            None, {inp.name: np.zeros(DETECTOR_INPUT_SHAPE, dtype=np.float32)}
        )[0]
    except Exception as exc:
        raise ModelValidationError(f"Detector ONNX inference failed: {exc}") from exc
    if (
        not isinstance(prediction, np.ndarray)
        or list(prediction.shape) != DETECTOR_OUTPUT_SHAPE
        or not np.issubdtype(prediction.dtype, np.floating)
        or not np.isfinite(prediction).all()
    ):
        raise ModelValidationError("Detector ONNX produced incompatible or non-finite output")
    return {
        "path": str(path.resolve()),
        "sha256": sha256_file(path),
        "input_name": inp.name,
        "input_shape": list(inp.shape),
        "output_name": out.name,
        "output_shape": list(out.shape),
        "class_count": len(classes),
        "metadata": {
            "task": metadata.get("task"),
            "imgsz": metadata.get("imgsz"),
            "description": metadata.get("description"),
        },
    }


def validate_classifier_onnx(path: Path) -> dict[str, Any]:
    """Validate a 32x32 -> 36-class V5.2 crop classifier (detail/hall)."""
    path = Path(path)
    if not path.is_file():
        raise ModelValidationError(f"Classifier ONNX not found: {path}")
    try:
        session = _open_session(path, intra_threads=1)
    except Exception as exc:
        raise ModelValidationError(f"Cannot load classifier ONNX {path.name}: {exc}") from exc
    inputs = session.get_inputs()
    outputs = session.get_outputs()
    if len(inputs) != 1 or len(outputs) != 1:
        raise ModelValidationError("Classifier ONNX must have one input and one output")
    inp = inputs[0]
    out = outputs[0]
    in_shape = list(inp.shape)
    if len(in_shape) != 4 or in_shape[1:] != CLASSIFIER_INPUT_SUFFIX:
        raise ModelValidationError(
            f"Classifier input must be [batch, 3, 32, 32], got {in_shape}"
        )
    first_dim = in_shape[0]
    if isinstance(first_dim, bool):
        raise ModelValidationError("Classifier batch dimension is invalid")
    if isinstance(first_dim, int):
        if first_dim < 1:
            raise ModelValidationError("Classifier batch dimension is invalid")
        batch = first_dim
    else:
        batch = 3
    out_shape = list(out.shape)
    if len(out_shape) != 2 or out_shape[-1] != CLASSIFIER_OUTPUT_FEATURES:
        raise ModelValidationError(
            f"Classifier output must have {CLASSIFIER_OUTPUT_FEATURES} probabilities, got {out_shape}"
        )
    if isinstance(out_shape[0], int) and not isinstance(out_shape[0], bool) and out_shape[0] != batch:
        raise ModelValidationError("Classifier input/output batch dimensions disagree")
    try:
        scores = session.run(
            None, {inp.name: np.zeros((batch, 3, 32, 32), dtype=np.float32)}
        )[0]
    except Exception as exc:
        raise ModelValidationError(f"Classifier ONNX inference failed: {exc}") from exc
    if (
        not isinstance(scores, np.ndarray)
        or list(scores.shape) != [batch, CLASSIFIER_OUTPUT_FEATURES]
        or not np.issubdtype(scores.dtype, np.floating)
        or not np.isfinite(scores).all()
        or scores.min() < 0
        or scores.max() > 1
        or not np.allclose(scores.sum(axis=1), 1.0, atol=0.01)
    ):
        raise ModelValidationError("Classifier ONNX must emit finite 36-class probabilities")
    return {
        "path": str(path.resolve()),
        "sha256": sha256_file(path),
        "input_name": inp.name,
        "input_shape": in_shape,
        "output_name": out.name,
        "output_shape": out_shape,
        "batch_probe": batch,
        "features": CLASSIFIER_OUTPUT_FEATURES,
    }


@dataclass(frozen=True)
class CandidateArtifacts:
    directory: Path
    main: Path
    detail: Path | None
    hall: Path | None
    labels: Path | None


def resolve_candidate_artifacts(candidate: Path) -> CandidateArtifacts:
    candidate = Path(candidate)
    if candidate.is_dir():
        directory = candidate.resolve()
        main = directory / MODEL_NAME
    elif candidate.is_file():
        main = candidate.resolve()
        directory = main.parent
    else:
        raise ModelValidationError(f"Candidate output not found: {candidate}")
    if not main.is_file():
        raise ModelValidationError(f"Candidate output must contain {MODEL_NAME}: {main}")
    detail = next(
        (directory / name for name in (DETAIL_R8_NAME, DETAIL_NAME) if (directory / name).is_file()),
        None,
    )
    hall = next(
        (directory / name for name in (HALL_R8_NAME, HALL_NAME) if (directory / name).is_file()),
        None,
    )
    labels = directory / LABELS_JSON if (directory / LABELS_JSON).is_file() else None
    return CandidateArtifacts(
        directory=directory,
        main=main.resolve(),
        detail=detail.resolve() if detail is not None else None,
        hall=hall.resolve() if hall is not None else None,
        labels=labels.resolve() if labels is not None else None,
    )


def validate_candidate_artifacts(candidate: Path, *, config: dict[str, Any] | None = None) -> dict[str, Any]:
    """Validate candidate detector plus optional replacement crop classifiers."""
    cfg = copy.deepcopy(config) if config is not None else load_vision_config(BUNDLED_CONFIG)
    validate_config(cfg)
    artifacts = resolve_candidate_artifacts(candidate)
    detector = validate_detector_onnx(artifacts.main, expected_classes=cfg["classes"])
    expected_labels = list(cfg["details"]["labels"])
    labels_info: dict[str, Any] | None = None
    if artifacts.labels is not None:
        try:
            labels = json.loads(artifacts.labels.read_text(encoding="utf-8"))
        except (OSError, ValueError) as exc:
            raise ModelValidationError(f"Invalid candidate labels.json: {exc}") from exc
        if labels != expected_labels:
            raise ModelValidationError(
                "Candidate labels.json does not match vision52.json details.labels"
            )
        labels_info = {
            "path": str(artifacts.labels),
            "sha256": sha256_file(artifacts.labels),
            "count": len(labels),
        }
    if (artifacts.detail is not None or artifacts.hall is not None) and artifacts.labels is None:
        raise ModelValidationError(
            "Replacement detail/hall classifiers require labels.json matching vision52 details"
        )
    detail_info = validate_classifier_onnx(artifacts.detail) if artifacts.detail is not None else None
    hall_info = validate_classifier_onnx(artifacts.hall) if artifacts.hall is not None else None
    return {
        "candidate": str(Path(candidate).resolve()),
        "main": str(artifacts.main),
        "detail": str(artifacts.detail) if artifacts.detail is not None else None,
        "hall": str(artifacts.hall) if artifacts.hall is not None else None,
        "labels": labels_info,
        "detector": detector,
        "detail_model": detail_info,
        "hall_model": hall_info,
        "replacement_classifiers": bool(detail_info or hall_info),
    }


# ---------------------------------------------------------------------------
# Held-out evaluation and promotion gates
# ---------------------------------------------------------------------------


def _box_iou(a: Sequence[float], b: Sequence[float]) -> float:
    ax1, ay1, ax2, ay2 = a
    bx1, by1, bx2, by2 = b
    ix1, iy1 = max(ax1, bx1), max(ay1, by1)
    ix2, iy2 = min(ax2, bx2), min(ay2, by2)
    intersection = max(0.0, ix2 - ix1) * max(0.0, iy2 - iy1)
    area_a = max(0.0, ax2 - ax1) * max(0.0, ay2 - ay1)
    area_b = max(0.0, bx2 - bx1) * max(0.0, by2 - by1)
    union = area_a + area_b - intersection
    return intersection / union if union > 0 else 0.0


def evaluate_onnx(
    model_path: Path,
    holdout: Sequence[HoldoutSample],
    *,
    config: dict[str, Any] | None = None,
    conf: float | None = None,
    iou: float = IOU_THRESHOLD,
    latency_repeats: int = 1,
) -> dict[str, Any]:
    """Measure V5.2 raw-decode accuracy and CPU latency on the hold-out set."""
    from collections import defaultdict

    cfg = copy.deepcopy(config) if config is not None else load_vision_config(BUNDLED_CONFIG)
    validate_config(cfg)
    classes = list(cfg["classes"])
    if int(latency_repeats) < 1:
        raise ValueError("latency_repeats must be at least 1")
    if not 0 < float(iou) <= 1:
        raise ValueError("iou must be in (0, 1]")
    conf_threshold = float(cfg["live"] if conf is None else conf)
    if not 0 <= conf_threshold <= 1:
        raise ValueError("conf must be in [0, 1]")
    model_path = Path(model_path)
    detector_info = validate_detector_onnx(model_path, expected_classes=classes)
    session = _open_session(model_path)
    input_name = session.get_inputs()[0].name
    try:
        from farmbot.vision52_decode import predictions as decode_predictions
    except ImportError as exc:  # pragma: no cover
        raise VisionCycleError("Cannot import farmbot.vision52_decode") from exc

    prepared = []
    for sample in holdout:
        image = cv2.imread(str(sample.image), cv2.IMREAD_COLOR)
        if image is None or image.size == 0:
            raise VisionCycleError(f"Cannot decode holdout image: {sample.image}")
        height, width = image.shape[:2]
        truth: dict[str, list[tuple[float, float, float, float]]] = defaultdict(list)
        for class_id, (x1, y1, x2, y2) in sample.pixel_boxes():
            if not 0 <= class_id < len(classes):
                raise VisionCycleError(f"Holdout sample {sample.image.name} has invalid class id")
            truth[classes[class_id]].append((float(x1), float(y1), float(x2), float(y2)))
        prepared.append((image, width, height, truth))
    if not prepared:
        raise VisionCycleError("Held-out evaluation requires at least one sample")

    policy = dict(cfg["policy"])

    def predict_once(image: np.ndarray, width: int, height: int):
        started = time.perf_counter()
        blob = cv2.dnn.blobFromImage(image, 1 / 255.0, (640, 480), swapRB=True)
        raw = session.run(None, {input_name: blob})[0]
        if raw.shape != (1, 64, 4800) or not np.isfinite(raw).all():
            raise VisionCycleError("Detector produced incompatible or non-finite output")
        ranked = decode_predictions(raw, cutoff=RAW_DECODE_CUTOFF, **policy)
        detections = []
        for class_id, score, coords in ranked:
            score = float(score)
            if score < conf_threshold or not 0 <= int(class_id) < len(classes):
                continue
            box = tuple(
                max(0, min(size - 1, round(float(value) * size / limit)))
                for value, size, limit in zip(
                    coords, (width, height, width, height), (640, 480, 640, 480)
                )
            )
            x, y, x2, y2 = box
            if x >= x2 or y >= y2:
                continue
            detections.append(
                (classes[int(class_id)], score, (float(x), float(y), float(x2), float(y2)))
            )
        elapsed_ms = (time.perf_counter() - started) * 1000.0
        return detections, elapsed_ms

    # Warm the ONNX session / allocator so latency samples are steady.
    predict_once(prepared[0][0], prepared[0][1], prepared[0][2])

    latency_samples: list[float] = []
    first_pass: list[list[tuple[str, float, tuple[float, float, float, float]]]] = []
    for repeat in range(int(latency_repeats)):
        for index, (image, width, height, _) in enumerate(prepared):
            detections, elapsed_ms = predict_once(image, width, height)
            latency_samples.append(elapsed_ms)
            if repeat == 0:
                first_pass.append(detections)

    per_class_raw: dict[str, dict[str, int]] = defaultdict(
        lambda: {"objects": 0, "predictions": 0, "matched": 0}
    )
    for index, detections in enumerate(first_pass):
        truth = prepared[index][3]
        for label, boxes in truth.items():
            per_class_raw[label]["objects"] += len(boxes)
        remaining = {label: list(boxes) for label, boxes in truth.items()}
        for label, _score, box in sorted(detections, key=lambda item: -item[1]):
            row = per_class_raw[label]
            row["predictions"] += 1
            candidates = remaining.get(label, [])
            best_iou = 0.0
            best_index = -1
            for candidate_index, candidate_box in enumerate(candidates):
                overlap = _box_iou(box, candidate_box)
                if overlap > best_iou:
                    best_iou = overlap
                    best_index = candidate_index
            if best_iou >= float(iou) and best_index >= 0:
                row["matched"] += 1
                candidates.pop(best_index)

    per_class: dict[str, dict[str, Any]] = {}
    for label in classes:
        if label not in per_class_raw:
            continue
        row = per_class_raw[label]
        objects = int(row["objects"])
        predictions = int(row["predictions"])
        matched = int(row["matched"])
        per_class[label] = {
            "objects": objects,
            "predictions": predictions,
            "matched": matched,
            "precision": round(matched / max(1, predictions), 6),
            "recall": round(matched / max(1, objects), 6),
        }
    objects = sum(row["objects"] for row in per_class_raw.values())
    predictions = sum(row["predictions"] for row in per_class_raw.values())
    matched = sum(row["matched"] for row in per_class_raw.values())
    precision = matched / max(1, predictions)
    recall = matched / max(1, objects)
    f1 = (2.0 * precision * recall / (precision + recall)) if (precision + recall) > 0 else 0.0
    latency_array = np.asarray(latency_samples, dtype=np.float64)
    return {
        "model": str(model_path.resolve()),
        "sha256": detector_info["sha256"],
        "images": len(prepared),
        "labelled": len(prepared),
        "conf": conf_threshold,
        "iou": float(iou),
        "objects": int(objects),
        "predictions": int(predictions),
        "matched": int(matched),
        "tp": int(matched),
        "fp": int(predictions - matched),
        "fn": int(objects - matched),
        "precision": round(float(precision), 6),
        "recall": round(float(recall), 6),
        "f1": round(float(f1), 6),
        "per_class": per_class,
        "p50_ms": round(float(np.percentile(latency_array, 50)), 4),
        "p95_ms": round(float(np.percentile(latency_array, 95)), 4),
        "mean_ms": round(float(latency_array.mean()), 4),
        "latency_samples": len(latency_samples),
        "latency_samples_ms": [round(float(value), 4) for value in latency_samples],
    }


def evaluate_promotion_gates(
    candidate: dict[str, Any],
    baseline: dict[str, Any],
    *,
    min_images: int = MIN_HOLDOUT_IMAGES,
    min_precision: float = 0.5,
    min_recall: float = 0.5,
    max_latency_ratio: float = 1.5,
) -> dict[str, Any]:
    """Compare candidate vs baseline accuracy and latency gates."""
    if max_latency_ratio <= 0:
        raise ValueError("max_latency_ratio must be positive")
    checks: dict[str, bool] = {}
    reasons: list[str] = []

    def check(name: str, ok: bool, reason: str) -> None:
        checks[name] = bool(ok)
        if not ok:
            reasons.append(reason)

    candidate_images = int(candidate.get("images", 0) or 0)
    baseline_images = int(baseline.get("images", 0) or 0)
    check(
        "holdout_images",
        candidate_images >= int(min_images) and candidate_images == baseline_images,
        f"Holdout requires at least {int(min_images)} images shared by baseline and candidate "
        f"(candidate={candidate_images}, baseline={baseline_images})",
    )
    candidate_precision = float(candidate.get("precision", 0.0) or 0.0)
    baseline_precision = float(baseline.get("precision", 0.0) or 0.0)
    precision_target = max(baseline_precision, float(min_precision))
    check(
        "precision",
        candidate_precision + 1e-9 >= precision_target,
        f"Candidate precision {candidate_precision:.4f} is below required {precision_target:.4f}",
    )
    candidate_recall = float(candidate.get("recall", 0.0) or 0.0)
    baseline_recall = float(baseline.get("recall", 0.0) or 0.0)
    recall_target = max(baseline_recall, float(min_recall))
    check(
        "recall",
        candidate_recall + 1e-9 >= recall_target,
        f"Candidate recall {candidate_recall:.4f} is below required {recall_target:.4f}",
    )
    candidate_p95 = float(candidate.get("p95_ms", 0.0) or 0.0)
    baseline_p95 = float(baseline.get("p95_ms", 0.0) or 0.0)
    latency_ok = (
        baseline_p95 > 0
        and candidate_p95 > 0
        and candidate_p95 <= float(max_latency_ratio) * baseline_p95 + 1e-9
    )
    check(
        "latency_p95",
        latency_ok,
        f"Candidate p95 latency {candidate_p95:.4f} ms exceeds "
        f"{float(max_latency_ratio):.2f}x baseline {baseline_p95:.4f} ms",
    )
    return {
        "passed": all(checks.values()),
        "checks": checks,
        "reasons": reasons,
        "thresholds": {
            "min_images": int(min_images),
            "min_precision": float(min_precision),
            "min_recall": float(min_recall),
            "max_latency_ratio": float(max_latency_ratio),
        },
    }


# ---------------------------------------------------------------------------
# Isolated model store: atomic multi-file generations and rollback
# ---------------------------------------------------------------------------


def _index_path(base: Path) -> Path:
    base = Path(base)
    return base.parent / (base.name + ".active.json")


def _lock_path(base: Path) -> Path:
    base = Path(base)
    return base.parent / (base.name + ".publishing")


def _history(base: Path) -> list[str]:
    index = _index_path(base)
    if not index.exists():
        return []
    try:
        items = json.loads(index.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise ValueError("Invalid model generation index") from exc
    if not isinstance(items, list) or not all(
        isinstance(key, str) and len(key) == 32 and key.isalnum() for key in items
    ):
        raise ValueError("Invalid model generation index")
    return items


def _generation_dir(base: Path, key: str) -> Path:
    base = Path(base)
    return base.parent / "generations" / key / base.name


def active_model_dir(base: Path) -> Path:
    """Return the directory for the active generation (or the original base)."""
    base = Path(base)
    items = _history(base)
    return _generation_dir(base, items[0]) if items else base


def archives(base: Path) -> list[str]:
    """List older generation keys (plus ``original``) like model_store.archives."""
    items = _history(base)
    return [*items[1:], "original"] if items else []


@contextmanager
def _writer(base: Path):
    base = Path(base)
    base.parent.mkdir(parents=True, exist_ok=True)
    lock = _lock_path(base)
    try:
        handle = lock.open("x")
    except FileExistsError as exc:
        raise VisionCycleError("Model publication is already in progress") from exc
    try:
        with handle:
            handle.write(str(os.getpid()))
            handle.flush()
        yield
    finally:
        lock.unlink(missing_ok=True)


def _publish(base: Path, items: list[str]) -> None:
    index = _index_path(base)
    index.parent.mkdir(parents=True, exist_ok=True)
    tmp_name = None
    try:
        with tempfile.NamedTemporaryFile(
            dir=index.parent, mode="w", encoding="utf-8", delete=False
        ) as out:
            tmp_name = out.name
            json.dump(items, out)
            out.flush()
            os.fsync(out.fileno())
        Path(tmp_name).replace(index)
        tmp_name = None
    finally:
        if tmp_name is not None:
            Path(tmp_name).unlink(missing_ok=True)


def _expected_matches(active_dir: Path, expected: Path | None) -> bool:
    if expected is None:
        return True
    exp = Path(expected).resolve()
    act = Path(active_dir).resolve()
    return exp == act or exp == (act / MODEL_NAME).resolve()


def smoke_model_set(directory: Path, *, canonical_config: dict[str, Any] | None = None) -> dict[str, Any]:
    """Validate a complete V5.2 model set and its checksum/config metadata."""
    directory = Path(directory).resolve()
    if not directory.is_dir():
        raise ModelValidationError(f"Model set directory not found: {directory}")
    for name in MODEL_SET_FILES:
        if not (directory / name).is_file():
            raise ModelValidationError(f"Model set is missing {name}: {directory}")
    try:
        config = load_vision_config(directory / CONFIG_NAME)
    except ValueError as exc:
        raise ModelValidationError(str(exc)) from exc
    canonical = (
        copy.deepcopy(canonical_config)
        if canonical_config is not None
        else load_vision_config(BUNDLED_CONFIG)
    )
    validate_config(canonical)
    if config["classes"] != canonical["classes"]:
        raise ModelValidationError("Model set classes do not match vision52 class order")
    if config["details"]["labels"] != canonical["details"]["labels"]:
        raise ModelValidationError("Model set detail labels do not match vision52 order")
    sha_map = config["sha256"]
    digests: dict[str, str] = {}
    for name in (MODEL_NAME, DETAIL_NAME, HALL_NAME):
        actual = sha256_file(directory / name)
        expected = sha_map.get(name)
        if not isinstance(expected, str) or expected != actual:
            raise ModelValidationError(f"V5.2 checksum mismatch for {name} in {directory}")
        digests[name] = actual
    detector = validate_detector_onnx(directory / MODEL_NAME, expected_classes=config["classes"])
    detail = validate_classifier_onnx(directory / DETAIL_NAME)
    hall = validate_classifier_onnx(directory / HALL_NAME)
    detail_r8 = None
    hall_r8 = None
    if (directory / DETAIL_R8_NAME).is_file():
        detail_r8 = validate_classifier_onnx(directory / DETAIL_R8_NAME)
    if (directory / HALL_R8_NAME).is_file():
        hall_r8 = validate_classifier_onnx(directory / HALL_R8_NAME)
    labels_path = directory / LABELS_JSON
    if labels_path.is_file():
        try:
            labels = json.loads(labels_path.read_text(encoding="utf-8"))
        except (OSError, ValueError) as exc:
            raise ModelValidationError(f"Invalid {LABELS_JSON} in {directory}: {exc}") from exc
        if labels != config["details"]["labels"]:
            raise ModelValidationError(f"{LABELS_JSON} does not match vision52 detail labels")
    return {
        "directory": str(directory),
        "sha256": digests,
        "detector": detector,
        "detail": detail,
        "hall": hall,
        "detail_r8": detail_r8,
        "hall_r8": hall_r8,
        "has_labels_json": labels_path.is_file(),
    }


def init_model_store(base: Path, *, source_assets: Path | None = None) -> Path:
    """Ensure an isolated model store exists, seeded from bundled assets if empty."""
    base = Path(base).resolve()
    source = Path(source_assets).resolve() if source_assets is not None else ASSETS_DIR.resolve()
    if base.exists():
        if not base.is_dir():
            raise VisionCycleError(f"Model store path is not a directory: {base}")
        if any(base.iterdir()):
            try:
                smoke_model_set(base)
            except Exception as exc:
                raise VisionCycleError(f"Invalid existing model store {base}: {exc}") from exc
            return base
        base.rmdir()
    try:
        smoke_model_set(source)
    except Exception as exc:
        raise VisionCycleError(f"Source model assets are invalid ({source}): {exc}") from exc
    base.parent.mkdir(parents=True, exist_ok=True)
    staging = base.parent / f".{base.name}.seed.{uuid4().hex}"
    staging.mkdir(parents=True)
    try:
        for name in MODEL_SET_FILES:
            shutil.copyfile(source / name, staging / name)
        smoke_model_set(staging)
        staging.replace(base)
    except Exception as exc:
        shutil.rmtree(staging, ignore_errors=True)
        raise VisionCycleError(f"Could not initialize model store {base}: {exc}") from exc
    return base


def promote_model(
    base: Path,
    candidate: Path,
    *,
    expected: Path | None = None,
) -> dict[str, Any]:
    """Atomically publish a validated candidate as the next model generation."""
    base = Path(base).resolve()
    if not base.is_dir():
        raise VisionCycleError(f"Model store is not initialized: {base}")
    with _writer(base):
        previous = active_model_dir(base)
        if expected is not None and not _expected_matches(previous, expected):
            raise ValueError("Baseline changed while training")
        previous_smoke = smoke_model_set(previous)
        previous_config = load_vision_config(previous / CONFIG_NAME)
        candidate_info = validate_candidate_artifacts(candidate, config=previous_config)
        artifacts = resolve_candidate_artifacts(candidate)
        detail_source = artifacts.detail or (previous / DETAIL_NAME)
        hall_source = artifacts.hall or (previous / HALL_NAME)
        if not detail_source.is_file():
            raise ModelValidationError(f"Detail classifier not found: {detail_source}")
        if not hall_source.is_file():
            raise ModelValidationError(f"Hall classifier not found: {hall_source}")
        key = uuid4().hex
        dest = _generation_dir(base, key)
        dest.mkdir(parents=True)
        try:
            shutil.copyfile(artifacts.main, dest / MODEL_NAME)
            shutil.copyfile(detail_source, dest / DETAIL_NAME)
            shutil.copyfile(detail_source, dest / DETAIL_R8_NAME)
            shutil.copyfile(hall_source, dest / HALL_NAME)
            shutil.copyfile(hall_source, dest / HALL_R8_NAME)
            labels = list(previous_config["details"]["labels"])
            _atomic_write_text(dest / LABELS_JSON, json.dumps(labels, indent=2) + "\n")
            new_config = copy.deepcopy(previous_config)
            sha_map = dict(new_config.get("sha256", {}))
            for name in (MODEL_NAME, DETAIL_NAME, HALL_NAME):
                sha_map[name] = sha256_file(dest / name)
            new_config["sha256"] = sha_map
            _atomic_write_text(dest / CONFIG_NAME, json.dumps(new_config, indent=2) + "\n")
            dest_smoke = smoke_model_set(dest)
            new_history = [key, *_history(base)][:MAX_HISTORY]
            _publish(base, new_history)
        except Exception:
            shutil.rmtree(dest.parent, ignore_errors=True)
            raise
    return {
        "previous": str(previous.resolve()),
        "active": str(dest.resolve()),
        "generation": key,
        "sha256": dest_smoke["sha256"],
        "previous_sha256": previous_smoke["sha256"],
        "history": new_history,
        "candidate_validation": candidate_info,
    }


def rollback_model(base: Path, *, expected: Path | None = None) -> dict[str, Any]:
    """Atomically restore the previous generation (or the original base)."""
    base = Path(base).resolve()
    if not base.is_dir():
        raise VisionCycleError(f"Model store is not initialized: {base}")
    with _writer(base):
        items = _history(base)
        if not items:
            raise ValueError("No previous generation")
        current = _generation_dir(base, items[0])
        if expected is not None and not _expected_matches(current, expected):
            raise ValueError("Active generation changed since inference")
        target = _generation_dir(base, items[1]) if len(items) > 1 else base
        if not target.is_dir():
            raise ModelValidationError(f"Previous generation directory is missing: {target}")
        target_smoke = smoke_model_set(target)
        remaining = items[1:]
        _publish(base, remaining)
    return {
        "previous": str(current.resolve()),
        "restored": str(target.resolve()),
        "remaining_history": remaining,
        "sha256": target_smoke["sha256"],
    }


def model_store_status(model_dir: Path) -> dict[str, Any]:
    base = Path(model_dir).resolve()
    items = _history(base)
    active = active_model_dir(base)
    info: dict[str, Any] = {
        "base": str(base),
        "active": str(active.resolve()),
        "history": items,
        "archives": archives(base),
        "valid": False,
        "sha256": None,
        "error": None,
    }
    if not base.is_dir():
        info["error"] = "Model store is not initialized"
        return info
    try:
        smoke = smoke_model_set(active)
        info["valid"] = True
        info["sha256"] = smoke["sha256"]
    except Exception as exc:
        info["error"] = str(exc)
    return info


# ---------------------------------------------------------------------------
# Configured local trainer executable
# ---------------------------------------------------------------------------

_URL_RE = re.compile(r"^[A-Za-z][A-Za-z0-9+.-]*://")


def _split_trainer_command(command: str | Sequence[str]) -> list[str]:
    if isinstance(command, (list, tuple)):
        tokens = [str(token) for token in command]
    elif isinstance(command, str):
        text = command.strip()
        if not text:
            raise VisionCycleError("Trainer command is empty")
        raw_path = text.lstrip("'\"")
        if raw_path.startswith(("\\\\", "//")):
            raise VisionCycleError("Trainer cannot be a UNC/network path")
        if _URL_RE.match(raw_path):
            raise VisionCycleError("Trainer must be a local executable, not a network URL")
        if os.name == "nt" and not text.startswith(("'", '"')) and re.match(r"^[a-zA-Z]:[\\/]", text):
            if not Path(text).is_file() and " " in text and not Path(text.split()[0]).suffix.lower() in {".exe", ".cmd", ".bat"}:
                raise VisionCycleError("Trainer executable not found or ambiguous. Quote paths with spaces.")
        if Path(text).is_file():
            tokens = [text]
        else:
            try:
                tokens = shlex.split(text, posix=(os.name != "nt"))
            except ValueError as exc:
                raise VisionCycleError(f"Invalid trainer command: {exc}") from exc
            if os.name == "nt":
                tokens = [
                    token[1:-1]
                    if len(token) >= 2 and token[0] == token[-1] and token[0] in ("'", '"')
                    else token
                    for token in tokens
                ]
    else:
        raise VisionCycleError("Trainer command must be a string or a sequence of arguments")
    if not tokens or not tokens[0].strip():
        raise VisionCycleError("Trainer command is empty")
    return tokens


def _resolve_local_executable(token: str) -> str:
    if _URL_RE.match(token):
        raise VisionCycleError("Trainer must be a local executable, not a network URL")
    if token.startswith("\\\\") or token.startswith("//"):
        raise VisionCycleError("Trainer cannot be a UNC/network path")
    candidate = Path(token)
    has_separator = any(sep in token for sep in (os.sep, "/", "\\")) or candidate.is_absolute()
    if has_separator:
        if not candidate.is_file():
            raise VisionCycleError(f"Trainer executable not found: {token}")
        return str(candidate.resolve())
    found = shutil.which(token)
    if not found:
        raise VisionCycleError(f"Trainer executable not found: {token}")
    resolved = Path(found).resolve()
    return str(resolved)


def resolve_trainer_command(
    trainer: str | Sequence[str] | None = None,
    *,
    extra_args: Sequence[str] = (),
) -> list[str]:
    """Resolve a configured local trainer executable (never a URL/cloud target)."""
    raw: str | Sequence[str] | None = trainer
    if raw is None or (isinstance(raw, str) and not raw.strip()) or (
        isinstance(raw, (list, tuple)) and not raw
    ):
        for name in TRAINER_ENV_VARS:
            value = os.environ.get(name, "").strip()
            if value:
                raw = value
                break
    if raw is None or (isinstance(raw, str) and not raw.strip()):
        raise VisionCycleError(
            "No local trainer configured; pass trainer or set FARM_VISION_TRAINER"
        )
    tokens = _split_trainer_command(raw)
    if any(("{" in token or "}" in token) for token in tokens[:1]):
        raise VisionCycleError("Trainer placeholders are not allowed in the executable token")
    executable = _resolve_local_executable(tokens[0])
    return [executable, *tokens[1:], *[str(arg) for arg in extra_args]]


def build_trainer_invocation(
    command: Sequence[str],
    *,
    data_yaml: Path,
    candidate_output: Path,
    classes_path: Path,
    baseline: Path,
    snapshot_dir: Path,
    work_dir: Path,
    extra_args: Sequence[str] = (),
) -> list[str]:
    values = {
        "data": str(Path(data_yaml).resolve()),
        "output": str(Path(candidate_output).resolve()),
        "classes": str(Path(classes_path).resolve()),
        "baseline": str(Path(baseline).resolve()),
        "dataset": str(Path(snapshot_dir).resolve()),
        "snapshot": str(Path(snapshot_dir).resolve()),
        "work": str(Path(work_dir).resolve()),
        "candidate_dir": str(Path(candidate_output).resolve().parent),
    }
    tokens = [str(token) for token in command]
    if any(("{" in token and "}" in token) for token in tokens[1:]):
        formatted = [tokens[0]]
        try:
            for token in tokens[1:]:
                formatted.append(token.format(**values))
        except (KeyError, IndexError, ValueError) as exc:
            raise VisionCycleError(f"Invalid trainer placeholder: {exc}") from exc
        return [*formatted, *[str(arg) for arg in extra_args]]
    return [
        *tokens,
        "--data",
        values["data"],
        "--output",
        values["output"],
        "--classes",
        values["classes"],
        *[str(arg) for arg in extra_args],
    ]


def _trainer_environment(paths: dict[str, str], extra: dict[str, str] | None = None) -> dict[str, str]:
    env = os.environ.copy()
    env.update(
        {
            "VISION_CYCLE_OFFLINE": "1",
            "HF_HUB_OFFLINE": "1",
            "TRANSFORMERS_OFFLINE": "1",
            "ULTRALYTICS_OFFLINE": "1",
        }
    )
    env.update(paths)
    if extra:
        for key, value in extra.items():
            env[str(key)] = str(value)
    return env


def run_local_trainer(
    command: Sequence[str],
    *,
    snapshot_dir: Path,
    data_yaml: Path,
    candidate_output: Path,
    classes_path: Path,
    baseline: Path,
    work_dir: Path,
    timeout: float = 3600.0,
    trainer_env: dict[str, str] | None = None,
    extra_args: Sequence[str] = (),
) -> dict[str, Any]:
    """Run the configured local trainer without a shell or network access."""
    work_dir = Path(work_dir).resolve()
    candidate_output = Path(candidate_output).resolve()
    candidate_output.parent.mkdir(parents=True, exist_ok=True)
    invocation = build_trainer_invocation(
        command,
        data_yaml=data_yaml,
        candidate_output=candidate_output,
        classes_path=classes_path,
        baseline=baseline,
        snapshot_dir=snapshot_dir,
        work_dir=work_dir,
        extra_args=extra_args,
    )
    env = _trainer_environment(
        {
            "VISION_CYCLE_DATA": str(Path(data_yaml).resolve()),
            "VISION_CYCLE_OUTPUT": str(candidate_output),
            "VISION_CYCLE_CLASSES": str(Path(classes_path).resolve()),
            "VISION_CYCLE_DATASET": str(Path(snapshot_dir).resolve()),
            "VISION_CYCLE_BASELINE": str(Path(baseline).resolve()),
            "VISION_CYCLE_WORK_DIR": str(work_dir),
        },
        trainer_env,
    )
    flags = getattr(subprocess, "CREATE_NO_WINDOW", 0) if os.name == "nt" else 0
    try:
        proc = subprocess.run(
            invocation,
            cwd=str(work_dir),
            env=env,
            capture_output=True,
            text=True,
            encoding="utf-8",
            errors="replace",
            timeout=float(timeout),
            creationflags=flags,
            check=False,
            shell=False,
        )
    except subprocess.TimeoutExpired as exc:
        raise VisionCycleError(f"Trainer timed out after {float(timeout):g} seconds") from exc
    except OSError as exc:
        raise VisionCycleError(f"Could not start local trainer: {exc}") from exc
    stdout_tail = (proc.stdout or "")[-1200:]
    stderr_tail = (proc.stderr or "")[-1200:]
    if proc.returncode != 0:
        detail = (stderr_tail or stdout_tail).strip()
        raise VisionCycleError(
            f"Trainer exited with code {proc.returncode}" + (f": {detail}" if detail else "")
        )
    if not candidate_output.exists():
        raise VisionCycleError(
            f"Trainer exited successfully but did not create candidate output: {candidate_output}"
        )
    return {
        "command": invocation,
        "returncode": int(proc.returncode),
        "stdout_tail": stdout_tail,
        "stderr_tail": stderr_tail,
    }


# ---------------------------------------------------------------------------
# End-to-end cycle
# ---------------------------------------------------------------------------


def run_cycle(
    *,
    dataset_dir: Path,
    work_dir: Path,
    model_dir: Path,
    holdout_dir: Path | None = None,
    examples_dir: Path | None = None,
    trainer: str | Sequence[str] | None = None,
    baseline: Path | None = None,
    promote: bool = False,
    min_holdout: int = MIN_HOLDOUT_IMAGES,
    dedup_distance: int = DEFAULT_DEDUP_DISTANCE,
    cluster_distance: int = DEFAULT_CLUSTER_DISTANCE,
    iou: float = IOU_THRESHOLD,
    conf: float | None = None,
    latency_repeats: int = 1,
    min_precision: float = 0.5,
    min_recall: float = 0.5,
    max_latency_ratio: float = 1.5,
    timeout: float = 3600.0,
    trainer_args: Sequence[str] = (),
    trainer_env: dict[str, str] | None = None,
) -> dict[str, Any]:
    """Run the full offline cycle: clean data, train locally, gate and promote."""
    config = load_vision_config(BUNDLED_CONFIG)
    dataset = validate_dataset(
        Path(dataset_dir),
        holdout_dir=holdout_dir,
        min_holdout=min_holdout,
        expected_classes=config["classes"],
    )
    trainer_cmd = resolve_trainer_command(trainer, extra_args=trainer_args)

    hard_summary: dict[str, Any] | None = None
    resolved_examples: Path | None = None
    if examples_dir is not None:
        resolved_examples = Path(examples_dir)
    elif (REPO_ROOT / "screens" / "hard_examples").is_dir():
        resolved_examples = REPO_ROOT / "screens" / "hard_examples"
    if resolved_examples is not None:
        hard_summary = collect_hard_examples(
            resolved_examples,
            dedup_distance=dedup_distance,
            cluster_distance=cluster_distance,
        )

    work_dir = Path(work_dir).resolve()
    work_dir.mkdir(parents=True, exist_ok=True)
    snapshot_dir = work_dir / "snapshot"
    candidate_output = work_dir / "candidate" / MODEL_NAME
    if snapshot_dir.exists() or candidate_output.parent.exists():
        raise FileExistsError(f"Work directory already contains snapshot or candidate: {work_dir}")

    data_yaml = write_training_snapshot(dataset, snapshot_dir)
    hard_compact: dict[str, Any] | None = None
    if hard_summary is not None:
        hard_report_path = work_dir / "hard_examples.json"
        _atomic_write_json(hard_report_path, hard_summary)
        hard_compact = {key: value for key, value in hard_summary.items() if key != "items"}
        hard_compact["report"] = str(hard_report_path)

    store_base = init_model_store(model_dir)
    expected_active = active_model_dir(store_base)
    if baseline is not None:
        baseline_path = Path(baseline)
        if baseline_path.is_dir():
            baseline_path = baseline_path / MODEL_NAME
        baseline_path = baseline_path.resolve()
    else:
        baseline_path = (expected_active / MODEL_NAME).resolve()

    baseline_eval = evaluate_onnx(
        baseline_path,
        dataset.holdout,
        config=config,
        conf=conf,
        iou=iou,
        latency_repeats=latency_repeats,
    )
    trainer_result = run_local_trainer(
        trainer_cmd,
        snapshot_dir=snapshot_dir,
        data_yaml=data_yaml,
        candidate_output=candidate_output,
        classes_path=snapshot_dir / "classes.txt",
        baseline=baseline_path,
        work_dir=work_dir,
        timeout=timeout,
        trainer_env=trainer_env,
    )
    candidate_info = validate_candidate_artifacts(candidate_output, config=config)
    candidate_eval = evaluate_onnx(
        Path(candidate_info["main"]),
        dataset.holdout,
        config=config,
        conf=conf,
        iou=iou,
        latency_repeats=latency_repeats,
    )
    gates = evaluate_promotion_gates(
        candidate_eval,
        baseline_eval,
        min_images=min_holdout,
        min_precision=min_precision,
        min_recall=min_recall,
        max_latency_ratio=max_latency_ratio,
    )
    report: dict[str, Any] = {
        "ok": True,
        "action": "evaluated",
        "promoted": False,
        "dataset": dataset.summary,
        "snapshot": {
            "dir": str(snapshot_dir),
            "data_yaml": str(data_yaml.resolve()),
        },
        "hard_examples": hard_compact,
        "trainer": trainer_result,
        "candidate_output": str(candidate_output),
        "candidate_validation": candidate_info,
        "baseline": baseline_eval,
        "candidate": candidate_eval,
        "gates": gates,
        "active_model_dir": str(expected_active.resolve()),
    }

    if promote and gates["passed"]:
        try:
            promotion = promote_model(store_base, candidate_output, expected=expected_active)
            report["promotion"] = promotion
            report["promoted"] = True
            report["action"] = "promoted"
        except Exception as exc:
            after = active_model_dir(store_base)
            restored = after.resolve() == expected_active.resolve()
            rollback_error = None
            if not restored:
                try:
                    rollback_result = rollback_model(store_base, expected=after)
                    restored = Path(rollback_result["restored"]).resolve() == expected_active.resolve()
                    report["rollback"] = rollback_result
                except Exception as rb_exc:
                    rollback_error = str(rb_exc)
            report["ok"] = False
            report["action"] = "rolled_back" if restored else "promotion_failed"
            report["error"] = f"Promotion failed: {exc}"
            if rollback_error is not None:
                report["rollback_error"] = rollback_error
    elif promote:
        report["action"] = "rejected"
    else:
        report["action"] = "evaluated"
    report["active_model_dir"] = str(active_model_dir(store_base).resolve())
    _atomic_write_json(work_dir / "report.json", report)
    return report


# ---------------------------------------------------------------------------
# Command line interface
# ---------------------------------------------------------------------------


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        description="Offline, gated V5.2 vision retraining cycle"
    )
    sub = parser.add_subparsers(dest="command", required=True)

    cycle = sub.add_parser("cycle", help="Validate data, train locally, evaluate and promote")
    cycle.add_argument("--dataset", type=Path, required=True, help="Verified dataset directory")
    cycle.add_argument("--holdout-dir", type=Path, default=None)
    cycle.add_argument("--examples-dir", type=Path, default=None)
    cycle.add_argument("--work-dir", type=Path, required=True)
    cycle.add_argument("--model-dir", type=Path, required=True, help="Isolated model store directory")
    cycle.add_argument("--trainer", "--train-cmd", dest="trainer", default=None)
    cycle.add_argument("--trainer-arg", action="append", default=[])
    cycle.add_argument("--baseline", type=Path, default=None)
    cycle.add_argument("--promote", action="store_true")
    cycle.add_argument("--min-holdout", type=int, default=MIN_HOLDOUT_IMAGES)
    cycle.add_argument("--dedup-distance", type=int, default=DEFAULT_DEDUP_DISTANCE)
    cycle.add_argument("--cluster-distance", type=int, default=DEFAULT_CLUSTER_DISTANCE)
    cycle.add_argument("--iou", type=float, default=IOU_THRESHOLD)
    cycle.add_argument("--conf", type=float, default=None)
    cycle.add_argument("--latency-repeats", type=int, default=1)
    cycle.add_argument("--min-precision", type=float, default=0.5)
    cycle.add_argument("--min-recall", type=float, default=0.5)
    cycle.add_argument("--max-latency-ratio", type=float, default=1.5)
    cycle.add_argument("--timeout", type=float, default=3600.0)
    cycle.add_argument("--json-out", type=Path, default=None)

    examples = sub.add_parser("examples", help="Deduplicate and cluster hard-example captures")
    examples.add_argument("--dir", dest="examples_dir", type=Path, required=True)
    examples.add_argument("--out", type=Path, default=None)
    examples.add_argument("--dedup-distance", type=int, default=DEFAULT_DEDUP_DISTANCE)
    examples.add_argument("--cluster-distance", type=int, default=DEFAULT_CLUSTER_DISTANCE)

    validate = sub.add_parser("validate", help="Validate verified dataset and hold-out labels")
    validate.add_argument("--dataset", type=Path, required=True)
    validate.add_argument("--holdout-dir", type=Path, default=None)
    validate.add_argument("--min-holdout", type=int, default=MIN_HOLDOUT_IMAGES)

    status = sub.add_parser("status", help="Show active model generation status")
    status.add_argument("--model-dir", type=Path, required=True)

    rollback = sub.add_parser("rollback", help="Atomically restore the previous generation")
    rollback.add_argument("--model-dir", type=Path, required=True)
    rollback.add_argument("--expected", type=Path, default=None)
    return parser


def main(argv: Sequence[str] | None = None) -> int:
    parser = build_parser()
    args = parser.parse_args(argv)
    try:
        if args.command == "cycle":
            report = run_cycle(
                dataset_dir=args.dataset,
                holdout_dir=args.holdout_dir,
                examples_dir=args.examples_dir,
                work_dir=args.work_dir,
                model_dir=args.model_dir,
                trainer=args.trainer,
                trainer_args=args.trainer_arg,
                baseline=args.baseline,
                promote=args.promote,
                min_holdout=args.min_holdout,
                dedup_distance=args.dedup_distance,
                cluster_distance=args.cluster_distance,
                iou=args.iou,
                conf=args.conf,
                latency_repeats=args.latency_repeats,
                min_precision=args.min_precision,
                min_recall=args.min_recall,
                max_latency_ratio=args.max_latency_ratio,
                timeout=args.timeout,
            )
            if args.json_out is not None:
                _atomic_write_json(args.json_out, report)
            print(json.dumps(report, indent=2, allow_nan=False))
            return 0 if report.get("ok") else 1
        if args.command == "examples":
            summary = collect_hard_examples(
                args.examples_dir,
                dedup_distance=args.dedup_distance,
                cluster_distance=args.cluster_distance,
            )
            if args.out is not None:
                _atomic_write_json(args.out, summary)
            compact = {key: value for key, value in summary.items() if key != "items"}
            if args.out is not None:
                compact["out"] = str(args.out.resolve())
            print(json.dumps(compact, indent=2, allow_nan=False))
            return 0
        if args.command == "validate":
            snapshot = validate_dataset(
                args.dataset,
                holdout_dir=args.holdout_dir,
                min_holdout=args.min_holdout,
            )
            print(json.dumps(snapshot.summary, indent=2, allow_nan=False))
            return 0
        if args.command == "status":
            print(json.dumps(model_store_status(args.model_dir), indent=2, allow_nan=False))
            return 0
        if args.command == "rollback":
            result = rollback_model(args.model_dir, expected=args.expected)
            print(json.dumps(result, indent=2, allow_nan=False))
            return 0
    except (VisionCycleError, ValueError, FileNotFoundError, FileExistsError, OSError) as exc:
        print(f"error: {exc}", file=sys.stderr)
        return 2
    return 2


if __name__ == "__main__":
    raise SystemExit(main())
