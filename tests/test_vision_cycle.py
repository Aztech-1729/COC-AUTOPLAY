"""Tests for the offline, gated V5.2 vision retraining cycle.

All fixtures here are synthetic (random-noise screens and tiny Constant-node
ONNX models) so the suite needs no emulator, no screenshots and no network.
"""

from __future__ import annotations

import json
import shutil
import sys
from pathlib import Path

import cv2
import numpy as np
import onnx
import pytest
from onnx import TensorProto, helper, numpy_helper

from scripts import vision_cycle as vc

CLASSES = vc.load_vision_config()["classes"]
DETAIL_LABELS = vc.load_vision_config()["details"]["labels"]

# Two detector-space boxes centred exactly on stride-8 cell centres. They are
# what both hold-out labels and the "good" Constant detector predict.
PRED_BOXES = (
    (4, 116, 60, 40, 40),   # cell col=14 row=7
    (10, 484, 324, 48, 32),  # cell col=60 row=40
)


# ---------------------------------------------------------------------------
# Synthetic fixture builders
# ---------------------------------------------------------------------------


def write_noise(path: Path, seed: int, shape: tuple[int, int] = (480, 640)) -> Path:
    image = np.random.default_rng(seed).integers(0, 256, (*shape, 3), dtype=np.uint8)
    path.parent.mkdir(parents=True, exist_ok=True)
    assert cv2.imwrite(str(path), image)
    return path


def yolo_line(class_id: int, cx: float, cy: float, w: float, h: float) -> str:
    return f"{class_id} {cx:.10f} {cy:.10f} {w:.10f} {h:.10f}"


def holdout_label_text() -> str:
    lines = []
    for class_id, cx, cy, w, h in PRED_BOXES:
        lines.append(
            yolo_line(class_id, cx / 640.0, cy / 480.0, w / 640.0, h / 480.0)
        )
    return "\n".join(lines) + "\n"


def make_detector_onnx(
    path: Path,
    boxes: tuple[tuple[int, float, float, float, float], ...] | list,
    *,
    names_value: str | None = None,
    include_names: bool = True,
    task: str | None = "detect",
    imgsz: str | None = "[480, 640]",
    input_name: str = "images",
    input_shape: list[int] | None = None,
    output_shape: list[int] | None = None,
    fill_value: float = 0.0,
    description: str | None = "synthetic test detector",
) -> Path:
    out_shape = list(output_shape or vc.DETECTOR_OUTPUT_SHAPE)
    raw = np.full(out_shape, fill_value, dtype=np.float32)
    if raw.ndim == 3 and raw.shape[0] == 1 and raw.shape[1] == 64:
        for class_id, cx, cy, w, h in boxes:
            col_f = (cx - 4) / 8
            row_f = (cy - 4) / 8
            col, row = round(col_f), round(row_f)
            assert abs(col * 8 + 4 - cx) < 1e-6 and abs(row * 8 + 4 - cy) < 1e-6
            index = row * 80 + col
            raw[0, 0, index] = cx
            raw[0, 1, index] = cy
            raw[0, 2, index] = w
            raw[0, 3, index] = h
            raw[0, 4 + class_id, index] = 1.0
    inp = helper.make_tensor_value_info(
        input_name, TensorProto.FLOAT, list(input_shape or vc.DETECTOR_INPUT_SHAPE)
    )
    out = helper.make_tensor_value_info("detections", TensorProto.FLOAT, out_shape)
    const = helper.make_node(
        "Constant",
        inputs=[],
        outputs=["detections"],
        value=numpy_helper.from_array(raw, name="det_value"),
    )
    graph = helper.make_graph([const], "synthetic_detector", [inp], [out])
    model = helper.make_model(
        graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=9
    )
    props = {"description": description}
    if include_names:
        props["names"] = (
            names_value if names_value is not None else repr(dict(enumerate(CLASSES)))
        )
    if task is not None:
        props["task"] = task
    if imgsz is not None:
        props["imgsz"] = imgsz
    helper.set_model_props(model, props)
    path.parent.mkdir(parents=True, exist_ok=True)
    onnx.save(model, str(path))
    return path


def make_classifier_onnx(
    path: Path,
    scores: np.ndarray,
    *,
    input_name: str = "images",
    batch: int = 3,
    spatial: int = 32,
) -> Path:
    scores = np.asarray(scores, dtype=np.float32)
    inp = helper.make_tensor_value_info(
        input_name, TensorProto.FLOAT, [batch, 3, spatial, spatial]
    )
    out = helper.make_tensor_value_info(
        "scores", TensorProto.FLOAT, list(scores.shape)
    )
    const = helper.make_node(
        "Constant",
        inputs=[],
        outputs=["scores"],
        value=numpy_helper.from_array(scores, name="score_value"),
    )
    graph = helper.make_graph([const], "synthetic_classifier", [inp], [out])
    model = helper.make_model(
        graph, opset_imports=[helper.make_opsetid("", 17)], ir_version=9
    )
    helper.set_model_props(model, {"description": "synthetic classifier"})
    path.parent.mkdir(parents=True, exist_ok=True)
    onnx.save(model, str(path))
    return path


@pytest.fixture(scope="session")
def detector_files(tmp_path_factory) -> dict[str, Path]:
    root = tmp_path_factory.mktemp("vision_cycle_models")
    good = make_detector_onnx(root / "good.onnx", PRED_BOXES)
    wrong = make_detector_onnx(
        root / "wrong.onnx", [(c + 1, cx, cy, w, h) for c, cx, cy, w, h in PRED_BOXES]
    )
    empty = make_detector_onnx(root / "empty.onnx", [])
    bad = make_detector_onnx(root / "bad.onnx", PRED_BOXES, include_names=False)
    return {"good": good, "wrong": wrong, "empty": empty, "bad": bad, "dir": root}


def make_dataset(
    base: Path,
    *,
    holdout_dir: Path | None = None,
    n_holdout: int = 10,
    holdout_label: str | None = None,
    train_seeds: tuple[int, ...] = (101, 102),
    valid_seeds: tuple[int, ...] = (201, 202),
    holdout_seeds: tuple[int, ...] | None = None,
    label_text: str = "4 0.5 0.5 0.1 0.1\n",
) -> Path:
    """Create a clean verified dataset with an independent hold-out folder."""
    base.mkdir(parents=True, exist_ok=True)
    (base / "classes.txt").write_text("\n".join(CLASSES) + "\n", encoding="utf-8")
    holdout = holdout_dir or (base / "holdout")
    holdout.mkdir(parents=True, exist_ok=True)
    label = holdout_label if holdout_label is not None else holdout_label_text()
    items = []
    for split, seeds in (("train", train_seeds), ("valid", valid_seeds)):
        for index, seed in enumerate(seeds):
            image_rel = f"images/{split}/{seed}.png"
            label_rel = f"labels/{split}/{seed}.txt"
            write_noise(base / image_rel, seed)
            (base / label_rel).parent.mkdir(parents=True, exist_ok=True)
            (base / label_rel).write_text(label_text, encoding="utf-8")
            items.append(
                {
                    "image": image_rel,
                    "label": label_rel,
                    "split": split,
                    "cluster_id": f"{split}-village-{index}",
                    "battle_id": f"{split}-battle-{index}",
                    "verified": True,
                    "needs_review": False,
                }
            )
    (base / "manifest.json").write_text(
        json.dumps({"items": items}, indent=2), encoding="utf-8"
    )
    seeds = holdout_seeds if holdout_seeds is not None else tuple(
        5000 + i for i in range(n_holdout)
    )
    for index, seed in enumerate(seeds):
        image_path = holdout / f"holdout_{index:02d}.png"
        write_noise(image_path, seed)
        image_path.with_suffix(".txt").write_text(label, encoding="utf-8")
    return base


# ---------------------------------------------------------------------------
# Hashing and hard-example ingestion
# ---------------------------------------------------------------------------


def test_dhash_and_hamming_basics():
    rng = np.random.default_rng(7)
    a = rng.integers(0, 256, (64, 64, 3), dtype=np.uint8)
    b = a.copy()
    c = rng.integers(0, 256, (64, 64, 3), dtype=np.uint8)
    assert vc.dhash(a) == vc.dhash(b)
    assert vc.hamming(vc.dhash(a), vc.dhash(b)) == 0
    assert 0 <= vc.dhash(c) < (1 << 64)
    assert vc.dhash(a) != vc.dhash(c)
    assert vc.hamming(0b1010, 0b0011) == 2
    gray = cv2.cvtColor(a, cv2.COLOR_BGR2GRAY)
    assert vc.dhash(gray) == vc.dhash(a)
    with pytest.raises(ValueError):
        vc.dhash(np.zeros((0, 0), dtype=np.uint8))


def test_collect_hard_examples_dedups_clusters_and_keeps_metadata(tmp_path):
    folder = tmp_path / "hard_examples"
    folder.mkdir()

    # 01 and 02 are byte-identical captures (02 is a duplicate).
    first = write_noise(folder / "01.png", 301, shape=(240, 320))
    write_noise(folder / "02.png", 301, shape=(240, 320))
    # 02 is only a duplicate if it has identical pixels; it is.
    third = write_noise(folder / "03.png", 302, shape=(240, 320))
    fourth = write_noise(folder / "04.png", 303, shape=(240, 320))
    (folder / "05_broken.png").write_bytes(b"not a png")

    (folder / "01.json").write_text(
        json.dumps(
            {
                "reasons": ["low_confidence", "missed"],
                "battle_id": "battle-A",
                "scene": "home",
                "stars": 2,
                "damage": 0.4,
                "detections": [{"class": "Town Hall", "score": 0.2}],
            }
        ),
        encoding="utf-8",
    )
    (folder / "02.json").write_text(
        json.dumps({"reasons": ["duplicate-copy"], "battle_id": "battle-A"}),
        encoding="utf-8",
    )
    # Same battle as 01 but a visually different frame -> linked into one cluster.
    (folder / "03.json").write_text(
        json.dumps({"reasons": ["wrong_class"], "battle_id": "battle-A", "scene": "scout"}),
        encoding="utf-8",
    )
    (folder / "04.json").write_text(
        json.dumps({"reasons": ["low_confidence"], "battle_id": "battle-B", "stars": 3}),
        encoding="utf-8",
    )

    report = vc.collect_hard_examples(folder)

    assert report["images_scanned"] == 5
    assert report["readable"] == 4
    assert report["unreadable_skipped"] == 1
    assert report["near_duplicates_skipped"] == 1
    assert report["kept"] == 3
    assert report["village_clusters"] == 2
    assert report["dedup_distance"] == vc.DEFAULT_DEDUP_DISTANCE
    assert report["cluster_distance"] == vc.DEFAULT_CLUSTER_DISTANCE

    by_name = {Path(item["image"]).name: item for item in report["items"]}
    assert set(by_name) == {"01.png", "03.png", "04.png"}
    assert first.is_file() and third.is_file() and fourth.is_file()
    assert by_name["01.png"]["reasons"] == ["low_confidence", "missed"]
    assert by_name["01.png"]["battle_id"] == "battle-A"
    assert by_name["01.png"]["scene"] == "home"
    assert by_name["01.png"]["stars"] == 2
    assert by_name["01.png"]["damage"] == 0.4
    assert by_name["01.png"]["detections"] == [{"class": "Town Hall", "score": 0.2}]
    assert by_name["03.png"]["scene"] == "scout"
    assert by_name["03.png"]["cluster_id"] == by_name["01.png"]["cluster_id"]
    assert by_name["04.png"]["cluster_id"] != by_name["01.png"]["cluster_id"]
    assert by_name["01.png"]["cluster_id"] == by_name["01.png"]["sha256"]
    assert by_name["01.png"]["sha256"] != by_name["03.png"]["sha256"]


def test_collect_hard_examples_validates_arguments(tmp_path):
    with pytest.raises(FileNotFoundError):
        vc.collect_hard_examples(tmp_path / "missing")
    folder = tmp_path / "examples"
    folder.mkdir()
    write_noise(folder / "a.png", 401, shape=(64, 64))
    with pytest.raises(ValueError):
        vc.collect_hard_examples(folder, dedup_distance=-1)
    with pytest.raises(ValueError):
        vc.collect_hard_examples(folder, cluster_distance=65)
    report = vc.collect_hard_examples(folder, dedup_distance=2, cluster_distance=0)
    assert report["kept"] == 1
    assert report["village_clusters"] == 1


# ---------------------------------------------------------------------------
# Label and dataset validation
# ---------------------------------------------------------------------------


def test_validate_yolo_label_accepts_and_rejects():
    boxes = vc.validate_yolo_label("0 0.5 0.5 0.2 0.4\n\n4 0.1 0.1 0.2 0.2\n")
    assert len(boxes) == 2
    assert boxes[0] == (0, 0.5, 0.5, 0.2, 0.4)
    assert boxes[1][0] == 4
    assert vc.validate_yolo_label("") == []

    bad = [
        "0 0.5 0.5 0.2",  # too few columns
        "0 0.5 0.5 0.2 0.4 0.1",  # too many columns
        "x 0.5 0.5 0.2 0.2",  # non-integer class
        "60 0.5 0.5 0.2 0.2",  # class out of range
        "-1 0.5 0.5 0.2 0.2",
        "1.0 0.5 0.5 0.2 0.2",
        "0 nan 0.5 0.2 0.2",
        "0 0.5 inf 0.2 0.2",
        "0 0.5 0.5 0 0.2",  # zero width
        "0 0.5 0.5 0.2 -0.1",
        "0 0.95 0.5 0.2 0.2",  # box leaves image
        "0 0.5 0.05 0.2 0.2",  # box leaves image
        "0 0.5 0.5 1.2 0.2",
        "0.5 0.5 0.2 0.2 0.2",
    ]
    for text in bad:
        with pytest.raises(ValueError):
            vc.validate_yolo_label(text, source="bad.txt")


def test_validate_dataset_accepts_clean_data_and_snapshot(tmp_path):
    dataset = make_dataset(tmp_path / "dataset")

    snapshot = vc.validate_dataset(dataset, min_holdout=10)

    assert snapshot.classes == tuple(CLASSES)
    assert snapshot.summary["train_images"] == 2
    assert snapshot.summary["valid_images"] == 2
    assert snapshot.summary["verified_total"] == 4
    assert snapshot.summary["unverified_skipped"] == 0
    assert snapshot.summary["holdout_images"] == 10
    assert snapshot.summary["holdout_boxes"] == 20
    assert len(snapshot.holdout) == 10
    assert snapshot.holdout_dir == (dataset / "holdout").resolve()

    out = tmp_path / "training_snapshot"
    data_yaml = vc.write_training_snapshot(snapshot, out)
    assert data_yaml == (out / "data.yaml").resolve()
    config = json.loads(data_yaml.read_text(encoding="utf-8"))
    assert config["names"] == CLASSES
    assert config["train"] == "train/images"
    assert config["val"] == "valid/images"
    assert (out / "classes.txt").read_text(encoding="utf-8").splitlines() == CLASSES
    samples = json.loads((out / "samples.json").read_text(encoding="utf-8"))
    assert len(samples) == 4
    assert {sample["split"] for sample in samples} == {"train", "valid"}
    train_images = sorted((out / "train" / "images").iterdir())
    train_labels = sorted((out / "train" / "labels").iterdir())
    valid_images = sorted((out / "valid" / "images").iterdir())
    assert len(train_images) == 2 and len(train_labels) == 2
    assert len(valid_images) == 2
    assert not any("holdout" in str(path).lower() for path in out.rglob("*"))


def test_validate_dataset_skips_unreviewed_items(tmp_path):
    dataset = make_dataset(tmp_path / "dataset")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    # An unverified, needs-review item with a broken label is ignored entirely.
    manifest["items"].append(
        {
            "image": "images/train/missing.png",
            "label": "labels/train/missing.txt",
            "split": "train",
            "cluster_id": "unreviewed",
            "verified": False,
            "needs_review": True,
        }
    )
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")

    snapshot = vc.validate_dataset(dataset)
    assert snapshot.summary["verified_total"] == 4
    assert snapshot.summary["unverified_skipped"] == 1
    assert snapshot.summary["train_images"] == 2


@pytest.mark.parametrize(
    "classes_text",
    [
        "\n".join(reversed(CLASSES)) + "\n",
        "\n".join(CLASSES[:-1]) + "\n",
        "\n".join([*CLASSES[:-1], "Renamed Class"]) + "\n",
    ],
)
def test_validate_dataset_rejects_wrong_classes(tmp_path, classes_text):
    dataset = make_dataset(tmp_path / "dataset")
    (dataset / "classes.txt").write_text(classes_text, encoding="utf-8")
    with pytest.raises(ValueError, match="classes.txt"):
        vc.validate_dataset(dataset)


def test_validate_dataset_rejects_bad_or_misplaced_labels(tmp_path):
    # Invalid YOLO label text.
    dataset = make_dataset(tmp_path / "dataset-bad-label")
    (dataset / "labels" / "train" / "101.txt").write_text("60 0.5 0.5 0.2 0.2\n")
    with pytest.raises(ValueError):
        vc.validate_dataset(dataset)

    # Path traversal outside the dataset root.
    dataset = make_dataset(tmp_path / "dataset-escape")
    (tmp_path / "outside.txt").write_text("0 0.5 0.5 0.1 0.1\n")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][0]["label"] = "../outside.txt"
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="escapes"):
        vc.validate_dataset(dataset)

    # Missing image file.
    dataset = make_dataset(tmp_path / "dataset-missing")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][0]["image"] = "images/train/nope.png"
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="Missing dataset image"):
        vc.validate_dataset(dataset)


def test_validate_dataset_only_accepts_strictly_verified_items(tmp_path):
    # Anything other than verified is True and needs_review is False is treated
    # as unreviewed and left out of the training snapshot.
    for index, (field, value) in enumerate(
        (("verified", False), ("needs_review", True), ("verified", "yes"), ("needs_review", None))
    ):
        dataset = make_dataset(tmp_path / f"dataset-{index}")
        manifest_path = dataset / "manifest.json"
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        manifest["items"][0][field] = value
        manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
        snapshot = vc.validate_dataset(dataset)
        assert snapshot.summary["verified_total"] == 3
        assert snapshot.summary["unverified_skipped"] == 1
        assert snapshot.summary["train_images"] == 1
        # The skipped image must not reach the trainer snapshot.
        out = tmp_path / f"snapshot-{index}"
        vc.write_training_snapshot(snapshot, out)
        exported = json.loads((out / "samples.json").read_text(encoding="utf-8"))
        assert len(exported) == 3
        assert not any(sample["sha256"] == vc.sha256_file(dataset / "images" / "train" / "101.png") for sample in exported)

    # Removing a verified item entirely from a split still fails.
    dataset = make_dataset(tmp_path / "dataset-no-valid", valid_seeds=(202,))
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"] = [item for item in manifest["items"] if item["split"] == "train"]
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="Both train and valid"):
        vc.validate_dataset(dataset)


def test_validate_dataset_rejects_duplicates_cluster_and_battle_leaks(tmp_path):
    # Exact duplicate image bytes across splits.
    dataset = make_dataset(tmp_path / "dup")
    write_noise(dataset / "images" / "valid" / "dup.png", 101)
    (dataset / "labels" / "valid" / "dup.txt").write_text("4 0.5 0.5 0.1 0.1\n")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"].append(
        {
            "image": "images/valid/dup.png",
            "label": "labels/valid/dup.txt",
            "split": "valid",
            "cluster_id": "valid-dup",
            "battle_id": "valid-dup-battle",
            "verified": True,
            "needs_review": False,
        }
    )
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="Duplicate image"):
        vc.validate_dataset(dataset)

    # Same village cluster id in train and valid.
    dataset = make_dataset(tmp_path / "cluster")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][2]["cluster_id"] = manifest["items"][0]["cluster_id"]
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="cluster"):
        vc.validate_dataset(dataset)

    # Same battle id in train and valid, even with different clusters.
    dataset = make_dataset(tmp_path / "battle")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"][2]["battle_id"] = manifest["items"][0]["battle_id"]
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    with pytest.raises(ValueError, match="battle"):
        vc.validate_dataset(dataset)

    # Visually near-identical image across splits (different bytes, same dhash).
    dataset = make_dataset(tmp_path / "near")
    # Use a smooth horizontal gradient for the train image and a copy with one
    # pixel changed for valid: the sha differs while the 9x8 dhash is identical.
    columns = np.arange(640, dtype=np.uint8)
    train_image = np.repeat(np.repeat(columns[None, :], 480, axis=0)[:, :, None], 3, axis=2)
    near = train_image.copy()
    near[0, 0, :] = 255 - near[0, 0, :]
    cv2.imwrite(str(dataset / "images" / "train" / "101.png"), train_image)
    near_path = dataset / "images" / "valid" / "near.png"
    cv2.imwrite(str(near_path), near)
    assert (dataset / "images" / "train" / "101.png").read_bytes() != near_path.read_bytes()
    (dataset / "labels" / "valid" / "near.txt").write_text("4 0.5 0.5 0.1 0.1\n")
    manifest_path = dataset / "manifest.json"
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["items"].append(
        {
            "image": "images/valid/near.png",
            "label": "labels/valid/near.txt",
            "split": "valid",
            "cluster_id": "valid-near",
            "verified": True,
            "needs_review": False,
        }
    )
    manifest_path.write_text(json.dumps(manifest), encoding="utf-8")
    assert vc.hamming(vc._dhash(train_image), vc._dhash(near)) <= vc.CROSS_SPLIT_DISTANCE
    with pytest.raises(ValueError, match="Near-duplicate image shared across splits"):
        vc.validate_dataset(dataset)


def test_validate_dataset_requires_both_splits_and_holdout_isolation(tmp_path):
    # Only a train split is not enough.
    dataset = make_dataset(tmp_path / "only-train", valid_seeds=())
    with pytest.raises(ValueError, match="Both train and valid"):
        vc.validate_dataset(dataset)

    # Missing hold-out label.
    dataset = make_dataset(tmp_path / "missing-holdout-label")
    (dataset / "holdout" / "holdout_00.txt").unlink()
    with pytest.raises(ValueError, match="missing its manual"):
        vc.validate_dataset(dataset)

    # Too few independent hold-out images.
    dataset = make_dataset(tmp_path / "few-holdout", n_holdout=9)
    with pytest.raises(ValueError, match="at least 10"):
        vc.validate_dataset(dataset)

    # Hold-out image duplicates a training image (same pixels).
    dataset = make_dataset(tmp_path / "holdout-dup")
    write_noise(dataset / "holdout" / "holdout_00.png", 101)
    with pytest.raises(ValueError, match="Duplicate holdout"):
        vc.validate_dataset(dataset)

    # Invalid label in hold-out is rejected, not silently skipped.
    dataset = make_dataset(tmp_path / "holdout-bad-label")
    (dataset / "holdout" / "holdout_03.txt").write_text("99 0.5 0.5 0.2 0.2\n")
    with pytest.raises(ValueError):
        vc.validate_dataset(dataset)

    # Hold-out sidecar sharing a training battle id is rejected.
    dataset = make_dataset(tmp_path / "holdout-battle")
    (dataset / "holdout" / "holdout_02.json").write_text(
        json.dumps({"battle_id": "train-battle-0"}), encoding="utf-8"
    )
    with pytest.raises(ValueError, match="battle"):
        vc.validate_dataset(dataset)

    # Explicit holdout dir override works; missing dir is reported.
    external = tmp_path / "external_holdout"
    dataset = make_dataset(tmp_path / "external", holdout_dir=external)
    snapshot = vc.validate_dataset(dataset, holdout_dir=external)
    assert snapshot.summary["holdout_images"] == 10
    with pytest.raises(ValueError, match="not found"):
        vc.validate_dataset(dataset, holdout_dir=tmp_path / "nope")


# ---------------------------------------------------------------------------
# ONNX format validation
# ---------------------------------------------------------------------------


def test_validate_detector_accepts_bundled_and_synthetic(detector_files):
    bundled = vc.validate_detector_onnx(vc.ASSETS_DIR / "v5_640.onnx")
    assert bundled["class_count"] == 60
    assert bundled["input_shape"] == [1, 3, 480, 640]
    assert bundled["output_shape"] == [1, 64, 4800]
    assert bundled["metadata"]["task"] == "detect"
    assert bundled["metadata"]["imgsz"] == "[480, 640]"

    fixture = vc.validate_detector_onnx(detector_files["good"])
    assert fixture["class_count"] == 60
    assert fixture["input_name"] == "images"

    # A JSON-encoded names map with string keys is also accepted.
    json_names = make_detector_onnx(
        detector_files["dir"] / "json_names.onnx",
        PRED_BOXES,
        names_value=json.dumps({str(i): name for i, name in enumerate(CLASSES)}),
    )
    assert vc.validate_detector_onnx(json_names)["class_count"] == 60


def test_validate_detector_rejects_incompatible_artifacts(tmp_path, detector_files):
    cases = {
        "input-name.onnx": dict(input_name="pixels"),
        "input-shape.onnx": dict(input_shape=[1, 3, 416, 416]),
        "wrong-classes.onnx": dict(
            names_value=repr(dict(enumerate(reversed(CLASSES))))
        ),
        "missing-names.onnx": dict(include_names=False),
        "wrong-task.onnx": dict(task="segment"),
        "wrong-imgsz.onnx": dict(imgsz="[640, 480]"),
        "bad-imgsz.onnx": dict(imgsz="640"),
        "nan-output.onnx": dict(fill_value=float("nan")),
        "inf-output.onnx": dict(fill_value=float("inf")),
    }
    for name, kwargs in cases.items():
        path = make_detector_onnx(tmp_path / name, (), **kwargs)
        with pytest.raises(vc.ModelValidationError):
            vc.validate_detector_onnx(path, expected_classes=CLASSES)

    wrong_shape = make_detector_onnx(
        tmp_path / "wrong-output.onnx", (), output_shape=[1, 64, 4799]
    )
    with pytest.raises(vc.ModelValidationError):
        vc.validate_detector_onnx(wrong_shape)

    corrupt = tmp_path / "corrupt.onnx"
    corrupt.write_bytes(b"not an onnx model")
    with pytest.raises(vc.ModelValidationError):
        vc.validate_detector_onnx(corrupt)

    with pytest.raises(vc.ModelValidationError):
        vc.validate_detector_onnx(tmp_path / "missing.onnx")

    # Wrong expected class list also fails even for a good artifact.
    with pytest.raises(vc.ModelValidationError):
        vc.validate_detector_onnx(
            detector_files["good"], expected_classes=list(reversed(CLASSES))
        )


def test_validate_classifier_accepts_bundled_and_checks_probabilities(tmp_path):
    detail = vc.validate_classifier_onnx(vc.ASSETS_DIR / "detail52.onnx")
    hall = vc.validate_classifier_onnx(vc.ASSETS_DIR / "hall_r6.onnx")
    for info in (detail, hall):
        assert info["features"] == 36
        assert info["input_shape"][1:] == [3, 32, 32]
        assert info["output_shape"][-1] == 36
        assert info["batch_probe"] >= 1

    good_scores = np.zeros((3, 36), dtype=np.float32)
    good_scores[:, 0] = 1.0
    good = make_classifier_onnx(tmp_path / "good_cls.onnx", good_scores)
    assert vc.validate_classifier_onnx(good)["features"] == 36

    # Wrong number of classes.
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(
            make_classifier_onnx(tmp_path / "cls35.onnx", np.zeros((3, 35), dtype=np.float32))
        )
    # Scores that do not sum to one.
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(
            make_classifier_onnx(tmp_path / "cls_sum.onnx", np.zeros((3, 36), dtype=np.float32))
        )
    # Scores outside [0, 1].
    negative = np.zeros((3, 36), dtype=np.float32)
    negative[:, 0] = 1.5
    negative[:, 1] = -0.5
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(make_classifier_onnx(tmp_path / "cls_neg.onnx", negative))
    # NaN scores.
    nan_scores = np.full((3, 36), np.nan, dtype=np.float32)
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(make_classifier_onnx(tmp_path / "cls_nan.onnx", nan_scores))
    # Wrong spatial size.
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(
            make_classifier_onnx(tmp_path / "cls64.onnx", good_scores, spatial=64)
        )
    with pytest.raises(vc.ModelValidationError):
        vc.validate_classifier_onnx(tmp_path / "missing_cls.onnx")


def test_validate_candidate_artifacts_with_and_without_replacement_classifiers(
    tmp_path, detector_files
):
    # Detector-only candidate directory.
    only_dir = tmp_path / "candidate-detector-only"
    only_dir.mkdir()
    shutil.copyfile(detector_files["good"], only_dir / vc.MODEL_NAME)
    info = vc.validate_candidate_artifacts(only_dir)
    assert info["replacement_classifiers"] is False
    assert info["detail"] is None and info["hall"] is None
    assert info["labels"] is None
    assert info["detector"]["class_count"] == 60

    # Passing the ONNX file directly is also supported.
    file_info = vc.validate_candidate_artifacts(only_dir / vc.MODEL_NAME)
    assert file_info["replacement_classifiers"] is False

    # Replacement classifiers require an exact labels.json sidecar.
    both_dir = tmp_path / "candidate-with-classifiers"
    both_dir.mkdir()
    shutil.copyfile(detector_files["good"], both_dir / vc.MODEL_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.DETAIL_NAME, both_dir / vc.DETAIL_R8_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.HALL_NAME, both_dir / vc.HALL_R8_NAME)
    with pytest.raises(vc.ModelValidationError, match="labels.json"):
        vc.validate_candidate_artifacts(both_dir)

    (both_dir / vc.LABELS_JSON).write_text(json.dumps(DETAIL_LABELS), encoding="utf-8")
    info = vc.validate_candidate_artifacts(both_dir)
    assert info["replacement_classifiers"] is True
    assert info["detail"] is not None and info["hall"] is not None
    assert info["labels"]["count"] == 36
    assert info["detail_model"]["features"] == 36
    assert info["hall_model"]["features"] == 36

    # Wrong label order in labels.json is rejected.
    (both_dir / vc.LABELS_JSON).write_text(
        json.dumps(list(reversed(DETAIL_LABELS))), encoding="utf-8"
    )
    with pytest.raises(vc.ModelValidationError, match="labels.json"):
        vc.validate_candidate_artifacts(both_dir)

    # Invalid replacement classifier is rejected.
    (both_dir / vc.LABELS_JSON).write_text(json.dumps(DETAIL_LABELS), encoding="utf-8")
    bad_scores = np.zeros((3, 36), dtype=np.float32)
    make_classifier_onnx(both_dir / vc.DETAIL_R8_NAME, bad_scores)
    with pytest.raises(vc.ModelValidationError):
        vc.validate_candidate_artifacts(both_dir)

    # Missing / malformed candidate locations.
    empty_dir = tmp_path / "empty-candidate"
    empty_dir.mkdir()
    with pytest.raises(vc.ModelValidationError, match="v5_640.onnx"):
        vc.validate_candidate_artifacts(empty_dir)
    with pytest.raises(vc.ModelValidationError, match="not found"):
        vc.validate_candidate_artifacts(tmp_path / "does-not-exist")


# ---------------------------------------------------------------------------
# Held-out evaluation and gates
# ---------------------------------------------------------------------------


def test_box_iou_basics():
    assert vc._box_iou((0, 0, 10, 10), (0, 0, 10, 10)) == pytest.approx(1.0)
    assert vc._box_iou((0, 0, 10, 10), (20, 20, 30, 30)) == 0.0
    # Intersection 5x10=50, union 100+100-50=150.
    assert vc._box_iou((0, 0, 10, 10), (5, 0, 15, 10)) == pytest.approx(50 / 150)
    assert vc._box_iou((0, 0, 0, 0), (0, 0, 0, 0)) == 0.0


def test_evaluate_onnx_reports_accuracy_and_latency(tmp_path, detector_files):
    dataset = vc.validate_dataset(make_dataset(tmp_path / "dataset"), min_holdout=10)

    good = vc.evaluate_onnx(detector_files["good"], dataset.holdout, latency_repeats=2)
    assert good["images"] == 10
    assert good["objects"] == 20
    assert good["predictions"] == 20
    assert good["matched"] == 20
    assert good["tp"] == 20 and good["fp"] == 0 and good["fn"] == 0
    assert good["precision"] == 1.0
    assert good["recall"] == 1.0
    assert good["f1"] == 1.0
    assert good["conf"] == pytest.approx(0.36)
    assert good["iou"] == pytest.approx(0.5)
    assert good["latency_samples"] == 20
    assert len(good["latency_samples_ms"]) == 20
    assert good["p50_ms"] > 0
    assert good["p95_ms"] >= good["p50_ms"]
    assert good["mean_ms"] > 0
    assert good["sha256"] == vc.sha256_file(detector_files["good"])
    class_names = {CLASSES[4], CLASSES[10]}
    assert set(good["per_class"]) == class_names
    for row in good["per_class"].values():
        assert row == {
            "objects": 10,
            "predictions": 10,
            "matched": 10,
            "precision": 1.0,
            "recall": 1.0,
        }

    empty = vc.evaluate_onnx(detector_files["empty"], dataset.holdout)
    assert empty["objects"] == 20
    assert empty["predictions"] == 0
    assert empty["matched"] == 0
    assert empty["precision"] == 0.0
    assert empty["recall"] == 0.0
    assert empty["f1"] == 0.0
    assert empty["tp"] == 0 and empty["fp"] == 0 and empty["fn"] == 20

    wrong = vc.evaluate_onnx(detector_files["wrong"], dataset.holdout)
    assert wrong["objects"] == 20
    assert wrong["predictions"] == 20
    assert wrong["matched"] == 0
    assert wrong["precision"] == 0.0
    assert wrong["recall"] == 0.0
    assert wrong["fp"] == 20 and wrong["fn"] == 20
    assert wrong["per_class"][CLASSES[4]] == {
        "objects": 10,
        "predictions": 0,
        "matched": 0,
        "precision": 0.0,
        "recall": 0.0,
    }
    assert wrong["per_class"][CLASSES[5]]["predictions"] == 10
    assert wrong["per_class"][CLASSES[5]]["matched"] == 0


def test_evaluate_onnx_cutoff_and_validation(tmp_path, detector_files):
    dataset = vc.validate_dataset(make_dataset(tmp_path / "dataset"), min_holdout=10)
    # A confidence threshold of exactly the decayed single-box score keeps the
    # prediction, while a higher threshold filters it out.
    kept = vc.evaluate_onnx(detector_files["good"], dataset.holdout, conf=0.6)
    assert kept["predictions"] == 20
    dropped = vc.evaluate_onnx(detector_files["good"], dataset.holdout, conf=0.7)
    assert dropped["predictions"] == 0
    assert dropped["recall"] == 0.0

    with pytest.raises(ValueError):
        vc.evaluate_onnx(detector_files["good"], dataset.holdout, conf=1.5)
    with pytest.raises(ValueError):
        vc.evaluate_onnx(detector_files["good"], dataset.holdout, iou=0.0)
    with pytest.raises(ValueError):
        vc.evaluate_onnx(detector_files["good"], dataset.holdout, latency_repeats=0)
    with pytest.raises(vc.VisionCycleError):
        vc.evaluate_onnx(detector_files["good"], [])
    bad_model = tmp_path / "bad.onnx"
    bad_model.write_bytes(b"nope")
    with pytest.raises(vc.ModelValidationError):
        vc.evaluate_onnx(bad_model, dataset.holdout)


def test_promotion_gates_compare_against_baseline_and_floors():
    baseline = {"images": 10, "precision": 0.8, "recall": 0.75, "p95_ms": 10.0}
    better = {"images": 10, "precision": 0.85, "recall": 0.8, "p95_ms": 12.0}
    result = vc.evaluate_promotion_gates(better, baseline)
    assert result["passed"] is True
    assert result["reasons"] == []
    assert result["checks"] == {
        "holdout_images": True,
        "precision": True,
        "recall": True,
        "latency_p95": True,
    }

    low_precision = dict(better, precision=0.79)
    result = vc.evaluate_promotion_gates(low_precision, baseline)
    assert result["passed"] is False
    assert result["checks"]["precision"] is False
    assert result["checks"]["recall"] is True
    assert any("precision" in reason.lower() for reason in result["reasons"])

    low_recall = dict(better, recall=0.5)
    result = vc.evaluate_promotion_gates(low_recall, baseline)
    assert result["passed"] is False
    assert result["checks"]["recall"] is False

    # Even when the baseline is weak, absolute floors apply.
    weak_baseline = {"images": 10, "precision": 0.1, "recall": 0.1, "p95_ms": 10.0}
    weak_candidate = {"images": 10, "precision": 0.49, "recall": 0.4, "p95_ms": 10.0}
    result = vc.evaluate_promotion_gates(weak_candidate, weak_baseline)
    assert result["passed"] is False
    assert result["checks"]["precision"] is False
    assert result["checks"]["recall"] is False

    # Latency ceiling is 1.5x baseline p95 by default.
    slow = dict(better, p95_ms=15.5)
    result = vc.evaluate_promotion_gates(slow, baseline)
    assert result["passed"] is False
    assert result["checks"]["latency_p95"] is False
    edge = dict(better, p95_ms=10.0 * 1.5)
    assert vc.evaluate_promotion_gates(edge, baseline)["passed"] is True
    custom = vc.evaluate_promotion_gates(dict(better, p95_ms=20.0), baseline, max_latency_ratio=2.0)
    assert custom["passed"] is True

    # Zero/missing timing is never accepted.
    no_timing = dict(better, p95_ms=0.0)
    assert vc.evaluate_promotion_gates(no_timing, baseline)["checks"]["latency_p95"] is False

    # Hold-out size and shared image count.
    too_few = dict(better, images=9)
    result = vc.evaluate_promotion_gates(too_few, dict(baseline, images=9))
    assert result["checks"]["holdout_images"] is False
    mismatch = dict(better, images=11)
    result = vc.evaluate_promotion_gates(mismatch, baseline)
    assert result["checks"]["holdout_images"] is False
    required = vc.evaluate_promotion_gates(better, baseline, min_images=11)
    assert required["checks"]["holdout_images"] is False

    with pytest.raises(ValueError):
        vc.evaluate_promotion_gates(better, baseline, max_latency_ratio=0)


# ---------------------------------------------------------------------------
# Isolated model store: promotion, rollback and failure cleanup
# ---------------------------------------------------------------------------


def test_init_model_store_seeds_from_bundled_assets(tmp_path):
    base = tmp_path / "store" / "vision52"
    out = vc.init_model_store(base)
    assert out == base.resolve()
    assert base.is_dir()
    for name in vc.MODEL_SET_FILES:
        assert (base / name).read_bytes() == (vc.ASSETS_DIR / name).read_bytes()
    # Idempotent on an already valid store.
    assert vc.init_model_store(base) == base.resolve()

    status = vc.model_store_status(base)
    assert status["valid"] is True
    assert status["error"] is None
    assert status["active"] == str(base.resolve())
    assert status["history"] == []
    assert status["archives"] == []
    assert status["sha256"][vc.MODEL_NAME] == vc.sha256_file(base / vc.MODEL_NAME)

    smoke = vc.smoke_model_set(base)
    assert smoke["detail"]["features"] == 36
    assert smoke["hall"]["features"] == 36
    assert smoke["has_labels_json"] is False
    assert smoke["detail_r8"] is None and smoke["hall_r8"] is None

    # An existing empty directory is seeded too.
    empty = tmp_path / "empty" / "vision52"
    empty.mkdir(parents=True)
    vc.init_model_store(empty)
    assert (empty / vc.MODEL_NAME).is_file()

    # Tampered model sets are rejected by the smoke check.
    tampered = tmp_path / "tampered"
    shutil.copytree(base, tampered)
    with (tampered / vc.MODEL_NAME).open("ab") as out:
        out.write(b"x")
    with pytest.raises(vc.ModelValidationError, match="checksum"):
        vc.smoke_model_set(tampered)

    corrupt_store = tmp_path / "corrupt" / "vision52"
    corrupt_store.mkdir(parents=True)
    (corrupt_store / "junk.txt").write_text("junk", encoding="utf-8")
    with pytest.raises(vc.VisionCycleError, match="Invalid existing model store"):
        vc.init_model_store(corrupt_store)


def test_promote_and_rollback_across_generations(tmp_path, detector_files):
    base = tmp_path / "models" / "vision52"
    vc.init_model_store(base)
    original = vc.active_model_dir(base)
    original_main_sha = vc.sha256_file(base / vc.MODEL_NAME)
    good_sha = vc.sha256_file(detector_files["good"])

    promo1 = vc.promote_model(base, detector_files["good"], expected=original)
    active1 = vc.active_model_dir(base)
    assert active1 == Path(promo1["active"])
    assert active1 != original and active1.resolve() != original.resolve()
    assert promo1["previous"] == str(original.resolve())
    assert promo1["history"] == [promo1["generation"]]
    assert promo1["generation"] == active1.parent.name
    assert vc.archives(base) == ["original"]
    assert vc.sha256_file(active1 / vc.MODEL_NAME) == good_sha
    assert promo1["sha256"][vc.MODEL_NAME] == good_sha
    assert promo1["previous_sha256"][vc.MODEL_NAME] == original_main_sha

    # Bundled classifiers are carried forward and mirrored under the R8 names.
    for name in (vc.DETAIL_NAME, vc.DETAIL_R8_NAME):
        assert (active1 / name).read_bytes() == (vc.ASSETS_DIR / vc.DETAIL_NAME).read_bytes()
    for name in (vc.HALL_NAME, vc.HALL_R8_NAME):
        assert (active1 / name).read_bytes() == (vc.ASSETS_DIR / vc.HALL_NAME).read_bytes()
    assert json.loads((active1 / vc.LABELS_JSON).read_text(encoding="utf-8")) == DETAIL_LABELS

    old_cfg = json.loads((vc.ASSETS_DIR / vc.CONFIG_NAME).read_text(encoding="utf-8"))
    new_cfg = json.loads((active1 / vc.CONFIG_NAME).read_text(encoding="utf-8"))
    for name in (vc.MODEL_NAME, vc.DETAIL_NAME, vc.HALL_NAME):
        assert new_cfg["sha256"][name] == vc.sha256_file(active1 / name)
    for key in ("classes", "details", "policy", "live", "scout"):
        assert new_cfg[key] == old_cfg[key]
    assert new_cfg["sha256"][vc.MODEL_NAME] != original_main_sha

    smoke = vc.smoke_model_set(active1)
    assert smoke["has_labels_json"] is True
    assert smoke["detail_r8"]["features"] == 36
    assert smoke["hall_r8"]["features"] == 36
    status = vc.model_store_status(base)
    assert status["valid"] is True
    assert status["active"] == str(active1.resolve())
    # The original seed directory is never mutated in place.
    assert vc.sha256_file(base / vc.MODEL_NAME) == original_main_sha

    # A second candidate that also ships replacement classifiers and labels.
    cand2 = tmp_path / "candidate2"
    cand2.mkdir()
    shutil.copyfile(detector_files["wrong"], cand2 / vc.MODEL_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.DETAIL_NAME, cand2 / vc.DETAIL_R8_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.HALL_NAME, cand2 / vc.HALL_R8_NAME)
    (cand2 / vc.LABELS_JSON).write_text(json.dumps(DETAIL_LABELS), encoding="utf-8")
    promo2 = vc.promote_model(base, cand2, expected=active1)
    active2 = vc.active_model_dir(base)
    assert active2 == Path(promo2["active"])
    assert active2 != active1
    assert promo2["history"] == [promo2["generation"], promo1["generation"]]
    assert vc.sha256_file(active2 / vc.MODEL_NAME) == vc.sha256_file(detector_files["wrong"])
    assert vc.archives(base) == [promo1["generation"], "original"]

    # First rollback restores the first promoted generation.
    rb1 = vc.rollback_model(base, expected=active2)
    assert Path(rb1["restored"]) == active1.resolve()
    assert Path(rb1["previous"]) == active2.resolve()
    assert vc.active_model_dir(base) == active1
    assert rb1["remaining_history"] == [promo1["generation"]]
    assert vc.sha256_file(active1 / vc.MODEL_NAME) == good_sha

    # Second rollback restores the untouched original seed.
    rb2 = vc.rollback_model(base, expected=active1)
    assert Path(rb2["restored"]) == original.resolve()
    assert vc.active_model_dir(base) == original
    assert rb2["remaining_history"] == []
    assert vc.archives(base) == []
    assert vc.model_store_status(base)["active"] == str(original.resolve())

    with pytest.raises(ValueError, match="No previous generation"):
        vc.rollback_model(base)


def test_promote_cleanup_lock_and_expected_guards(tmp_path, detector_files, monkeypatch):
    base = tmp_path / "models" / "vision52"
    vc.init_model_store(base)
    original = vc.active_model_dir(base).resolve()
    generations = base.parent / "generations"

    # Invalid candidate never creates a generation directory.
    with pytest.raises(vc.ModelValidationError, match="not found"):
        vc.promote_model(base, tmp_path / "missing-candidate")
    assert vc.active_model_dir(base).resolve() == original
    assert not generations.exists() or not any(generations.iterdir())

    # Invalid replacement classifier leaves no partial generation behind.
    bad_cand = tmp_path / "bad-candidate"
    bad_cand.mkdir()
    shutil.copyfile(detector_files["good"], bad_cand / vc.MODEL_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.DETAIL_NAME, bad_cand / vc.DETAIL_R8_NAME)
    shutil.copyfile(vc.ASSETS_DIR / vc.HALL_NAME, bad_cand / vc.HALL_R8_NAME)
    # Missing labels.json for replacement classifiers.
    with pytest.raises(vc.ModelValidationError, match="labels.json"):
        vc.promote_model(base, bad_cand)
    assert vc.active_model_dir(base).resolve() == original
    assert not generations.exists() or not any(generations.iterdir())

    # Baseline moving under us is refused.
    with pytest.raises(ValueError, match="Baseline changed"):
        vc.promote_model(base, detector_files["good"], expected=tmp_path / "other")
    assert vc.active_model_dir(base).resolve() == original

    # A failure while publishing cleans up the staged generation.
    def broken_publish(base_path, items):
        raise RuntimeError("disk full while publishing")

    monkeypatch.setattr(vc, "_publish", broken_publish)
    with pytest.raises(RuntimeError, match="disk full while publishing"):
        vc.promote_model(base, detector_files["good"])
    assert vc.active_model_dir(base).resolve() == original
    assert not any(generations.iterdir())
    monkeypatch.undo()

    # A concurrent publisher holding the lock blocks promotion.
    lock = base.parent / (base.name + ".publishing")
    lock.write_text("12345", encoding="utf-8")
    try:
        with pytest.raises(vc.VisionCycleError, match="already in progress"):
            vc.promote_model(base, detector_files["good"])
        assert vc.active_model_dir(base).resolve() == original
    finally:
        lock.unlink(missing_ok=True)

    promo = vc.promote_model(base, detector_files["good"])
    active = vc.active_model_dir(base).resolve()
    assert active == Path(promo["active"])
    assert not lock.exists()

    # Rollback refuses to act if the active generation changed since selection.
    with pytest.raises(ValueError, match="Active generation changed"):
        vc.rollback_model(base, expected=original)
    assert vc.active_model_dir(base).resolve() == active

    # A missing previous generation directory is reported, not skipped.
    promo2 = vc.promote_model(base, detector_files["wrong"])
    active2 = vc.active_model_dir(base).resolve()
    assert active2 == Path(promo2["active"])
    first_generation = vc._generation_dir(base, promo["generation"])
    shutil.rmtree(first_generation)
    with pytest.raises(vc.ModelValidationError, match="missing"):
        vc.rollback_model(base, expected=vc.active_model_dir(base))
    assert vc.active_model_dir(base).resolve() == active2


def test_history_is_capped_at_max_generations(tmp_path, detector_files):
    base = tmp_path / "models" / "vision52"
    vc.init_model_store(base)
    generation_keys = []
    for _ in range(vc.MAX_HISTORY + 2):
        promo = vc.promote_model(base, detector_files["good"])
        generation_keys.append(promo["generation"])
    history = vc._history(base)
    assert len(history) == vc.MAX_HISTORY
    assert history == list(reversed(generation_keys[-vc.MAX_HISTORY:]))
    assert vc.active_model_dir(base).resolve() == Path(
        vc.model_store_status(base)["active"]
    )
    # Rollbacks can walk the retained history back to the original seed.
    for _ in range(vc.MAX_HISTORY):
        vc.rollback_model(base)
    assert vc._history(base) == []
    assert vc.active_model_dir(base).resolve() == base.resolve()
    assert vc.sha256_file(base / vc.MODEL_NAME) == vc.sha256_file(vc.ASSETS_DIR / vc.MODEL_NAME)


# ---------------------------------------------------------------------------
# Configured local trainer
# ---------------------------------------------------------------------------


FAKE_TRAINER = '''
import argparse, json, os, shutil, sys
from pathlib import Path

p = argparse.ArgumentParser()
p.add_argument("--fixture", required=True)
p.add_argument("--variant", default="good")
p.add_argument("--data", required=True)
p.add_argument("--output", required=True)
p.add_argument("--classes", required=False, default="")
a, extra = p.parse_known_args()

record = {
    "data": a.data,
    "classes": a.classes,
    "output": a.output,
    "cwd": os.getcwd(),
    "extra": extra,
    "env": {k: os.environ.get(k) for k in (
        "VISION_CYCLE_OFFLINE", "HF_HUB_OFFLINE", "VISION_CYCLE_DATA",
        "VISION_CYCLE_OUTPUT", "VISION_CYCLE_CLASSES", "VISION_CYCLE_DATASET",
        "VISION_CYCLE_BASELINE", "VISION_CYCLE_WORK_DIR", "CUSTOM_FLAG")},
}
Path(a.output).parent.mkdir(parents=True, exist_ok=True)
Path(a.output).with_name("trainer_record.json").write_text(json.dumps(record))
if a.variant == "fail":
    sys.stderr.write("boom from trainer")
    sys.exit(7)
if a.variant == "no_output":
    sys.exit(0)
source = Path(a.fixture) / (a.variant + ".onnx")
shutil.copyfile(source, a.output)
print("trained " + a.variant)
'''


@pytest.fixture
def fake_trainer(tmp_path) -> Path:
    script = tmp_path / "fake_trainer.py"
    script.write_text(FAKE_TRAINER, encoding="utf-8")
    return script


def make_trainer_cmd(fake_trainer: Path, detector_files, variant: str) -> list[str]:
    return [
        sys.executable,
        str(fake_trainer),
        "--fixture",
        str(detector_files["dir"]),
        "--variant",
        variant,
    ]


def test_resolve_trainer_rejects_network_and_missing(monkeypatch, tmp_path):
    for name in vc.TRAINER_ENV_VARS:
        monkeypatch.delenv(name, raising=False)
    with pytest.raises(vc.VisionCycleError, match="No local trainer"):
        vc.resolve_trainer_command(None)
    with pytest.raises(vc.VisionCycleError, match="network URL"):
        vc.resolve_trainer_command("https://example.com/trainer.exe")
    with pytest.raises(vc.VisionCycleError, match="network URL"):
        vc.resolve_trainer_command("ftp://example.com/trainer.exe")
    with pytest.raises(vc.VisionCycleError, match="UNC"):
        vc.resolve_trainer_command(r"\\server\share\trainer.exe")
    with pytest.raises(vc.VisionCycleError, match="UNC"):
        vc.resolve_trainer_command(["//server/share/trainer"])
    with pytest.raises(vc.VisionCycleError, match="not found"):
        vc.resolve_trainer_command([str(tmp_path / "missing-trainer.exe")])
    with pytest.raises(vc.VisionCycleError, match="not found"):
        vc.resolve_trainer_command(str(tmp_path / "missing-trainer.exe"))
    with pytest.raises(vc.VisionCycleError, match="not found"):
        vc.resolve_trainer_command(f'"{tmp_path / "missing-trainer.exe"}"')
    with pytest.raises(vc.VisionCycleError, match="not found"):
        vc.resolve_trainer_command("definitely-not-a-real-trainer-binary")
    with pytest.raises(vc.VisionCycleError, match="No local trainer"):
        vc.resolve_trainer_command("   ")
    with pytest.raises(
        vc.VisionCycleError, match="No local trainer|Trainer command is empty"
    ):
        vc.resolve_trainer_command([])
    with pytest.raises(vc.VisionCycleError, match="placeholders"):
        vc.resolve_trainer_command("{trainer}")
    with pytest.raises(vc.VisionCycleError, match="sequence"):
        vc.resolve_trainer_command(123)


def test_resolve_trainer_env_fallback_and_quoting(monkeypatch):
    for name in vc.TRAINER_ENV_VARS:
        monkeypatch.delenv(name, raising=False)
    exe = str(Path(sys.executable).resolve())
    monkeypatch.setenv("FARM_VISION_TRAINER", f'"{exe}" --flag "two words"')
    cmd = vc.resolve_trainer_command(None, extra_args=["--extra"])
    assert Path(cmd[0]).resolve() == Path(exe).resolve()
    assert cmd[1:] == ["--flag", "two words", "--extra"]

    # An earlier env var wins if it is set.
    monkeypatch.setenv("FARM_VISION_TRAINER", f'"{exe}" --first')
    monkeypatch.setenv("FARM_TRAINER", f'"{exe}" --second')
    assert vc.resolve_trainer_command(None)[1:] == ["--first"]

    # Explicit trainer overrides the environment.
    assert vc.resolve_trainer_command([exe, "--explicit"])[1:] == ["--explicit"]

    # A bare quoted path is treated as the executable itself.
    bare = vc.resolve_trainer_command(f'"{exe}"')
    assert Path(bare[0]).resolve() == Path(exe).resolve()


def test_build_trainer_invocation_default_and_placeholders(tmp_path):
    fake = tmp_path / "trainer.bin"
    fake.write_bytes(b"")
    cmd = vc.resolve_trainer_command([str(fake), "--epochs", "3"])
    data_yaml = tmp_path / "snap" / "data.yaml"
    candidate = tmp_path / "cand" / vc.MODEL_NAME
    classes = tmp_path / "snap" / "classes.txt"
    baseline = tmp_path / "base" / vc.MODEL_NAME
    snapshot = tmp_path / "snap"
    work = tmp_path / "work"

    default = vc.build_trainer_invocation(
        cmd,
        data_yaml=data_yaml,
        candidate_output=candidate,
        classes_path=classes,
        baseline=baseline,
        snapshot_dir=snapshot,
        work_dir=work,
        extra_args=["--seed", "1"],
    )
    assert default == [
        str(fake.resolve()),
        "--epochs",
        "3",
        "--data",
        str(data_yaml.resolve()),
        "--output",
        str(candidate.resolve()),
        "--classes",
        str(classes.resolve()),
        "--seed",
        "1",
    ]

    placeholder_cmd = vc.resolve_trainer_command(
        [
            str(fake),
            "--data={data}",
            "--out",
            "{output}",
            "--classes",
            "{classes}",
            "--baseline",
            "{baseline}",
            "--dataset",
            "{dataset}",
            "--work",
            "{work}",
            "--candidate-dir",
            "{candidate_dir}",
        ]
    )
    formatted = vc.build_trainer_invocation(
        placeholder_cmd,
        data_yaml=data_yaml,
        candidate_output=candidate,
        classes_path=classes,
        baseline=baseline,
        snapshot_dir=snapshot,
        work_dir=work,
    )
    assert formatted == [
        str(fake.resolve()),
        f"--data={data_yaml.resolve()}",
        "--out",
        str(candidate.resolve()),
        "--classes",
        str(classes.resolve()),
        "--baseline",
        str(baseline.resolve()),
        "--dataset",
        str(snapshot.resolve()),
        "--work",
        str(work.resolve()),
        "--candidate-dir",
        str(candidate.resolve().parent),
    ]

    with pytest.raises(vc.VisionCycleError, match="placeholder"):
        vc.build_trainer_invocation(
            [str(fake), "{missing}"],
            data_yaml=data_yaml,
            candidate_output=candidate,
            classes_path=classes,
            baseline=baseline,
            snapshot_dir=snapshot,
            work_dir=work,
        )


def test_run_local_trainer_success_failure_timeout_and_missing_output(
    tmp_path, detector_files, fake_trainer
):
    work = tmp_path / "work"
    work.mkdir()
    snapshot = work / "snapshot"
    snapshot.mkdir()
    data_yaml = snapshot / "data.yaml"
    data_yaml.write_text("{}", encoding="utf-8")
    classes = snapshot / "classes.txt"
    classes.write_text("\n".join(CLASSES), encoding="utf-8")
    baseline = tmp_path / "baseline.onnx"
    baseline.write_bytes(b"baseline")
    candidate = work / "candidate" / vc.MODEL_NAME

    command = vc.resolve_trainer_command(make_trainer_cmd(fake_trainer, detector_files, "good"))
    result = vc.run_local_trainer(
        command,
        snapshot_dir=snapshot,
        data_yaml=data_yaml,
        candidate_output=candidate,
        classes_path=classes,
        baseline=baseline,
        work_dir=work,
        trainer_env={"CUSTOM_FLAG": "on"},
    )
    assert result["returncode"] == 0
    assert "trained good" in result["stdout_tail"]
    assert candidate.read_bytes() == detector_files["good"].read_bytes()
    assert "--data" in result["command"] and "--output" in result["command"]
    record = json.loads((candidate.parent / "trainer_record.json").read_text(encoding="utf-8"))
    assert Path(record["cwd"]) == work.resolve()
    assert Path(record["data"]) == data_yaml.resolve()
    assert Path(record["classes"]) == classes.resolve()
    assert Path(record["output"]) == candidate.resolve()
    env = record["env"]
    assert env["VISION_CYCLE_OFFLINE"] == "1"
    assert env["HF_HUB_OFFLINE"] == "1"
    assert env["VISION_CYCLE_DATA"] == str(data_yaml.resolve())
    assert env["VISION_CYCLE_OUTPUT"] == str(candidate.resolve())
    assert env["VISION_CYCLE_CLASSES"] == str(classes.resolve())
    assert env["VISION_CYCLE_DATASET"] == str(snapshot.resolve())
    assert env["VISION_CYCLE_BASELINE"] == str(baseline.resolve())
    assert env["VISION_CYCLE_WORK_DIR"] == str(work.resolve())
    assert env["CUSTOM_FLAG"] == "on"

    # Placeholder mode avoids appending duplicate flags.
    placeholder_cmd = vc.resolve_trainer_command(
        [
            sys.executable,
            str(fake_trainer),
            "--fixture",
            str(detector_files["dir"]),
            "--variant",
            "good",
            "--data",
            "{data}",
            "--output",
            "{output}",
            "--classes",
            "{classes}",
        ]
    )
    candidate2 = work / "candidate2" / vc.MODEL_NAME
    result2 = vc.run_local_trainer(
        placeholder_cmd,
        snapshot_dir=snapshot,
        data_yaml=data_yaml,
        candidate_output=candidate2,
        classes_path=classes,
        baseline=baseline,
        work_dir=work,
    )
    assert result2["returncode"] == 0
    assert candidate2.is_file()
    assert "--data" in result2["command"]

    # Non-zero trainer exit is reported with stderr.
    fail_candidate = work / "fail" / vc.MODEL_NAME
    with pytest.raises(vc.VisionCycleError, match="code 7"):
        vc.run_local_trainer(
            vc.resolve_trainer_command(make_trainer_cmd(fake_trainer, detector_files, "fail")),
            snapshot_dir=snapshot,
            data_yaml=data_yaml,
            candidate_output=fail_candidate,
            classes_path=classes,
            baseline=baseline,
            work_dir=work,
        )
    try:
        vc.run_local_trainer(
            vc.resolve_trainer_command(make_trainer_cmd(fake_trainer, detector_files, "fail")),
            snapshot_dir=snapshot,
            data_yaml=data_yaml,
            candidate_output=work / "fail2" / vc.MODEL_NAME,
            classes_path=classes,
            baseline=baseline,
            work_dir=work,
        )
    except vc.VisionCycleError as exc:
        assert "boom from trainer" in str(exc)

    # Exit zero without creating the output is still a failure.
    with pytest.raises(vc.VisionCycleError, match="did not create candidate output"):
        vc.run_local_trainer(
            vc.resolve_trainer_command(make_trainer_cmd(fake_trainer, detector_files, "no_output")),
            snapshot_dir=snapshot,
            data_yaml=data_yaml,
            candidate_output=work / "nothing" / vc.MODEL_NAME,
            classes_path=classes,
            baseline=baseline,
            work_dir=work,
        )

    # A hung trainer is stopped by the timeout.
    with pytest.raises(vc.VisionCycleError, match="timed out"):
        vc.run_local_trainer(
            vc.resolve_trainer_command([sys.executable, "-c", "import time; time.sleep(5)"]),
            snapshot_dir=snapshot,
            data_yaml=data_yaml,
            candidate_output=work / "timeout" / vc.MODEL_NAME,
            classes_path=classes,
            baseline=baseline,
            work_dir=work,
            timeout=0.25,
        )


# ---------------------------------------------------------------------------
# End-to-end offline cycle
# ---------------------------------------------------------------------------


def make_hard_examples(folder: Path) -> Path:
    folder.mkdir(parents=True, exist_ok=True)
    for index, seed in enumerate((701, 702, 703)):
        path = write_noise(folder / f"example_{index}.png", seed, shape=(240, 320))
        path.with_suffix(".json").write_text(
            json.dumps(
                {
                    "reasons": ["low_confidence"],
                    "battle_id": f"hard-battle-{index % 2}",
                    "scene": "home",
                    "stars": index,
                    "damage": 0.1 * index,
                    "detections": [],
                }
            ),
            encoding="utf-8",
        )
    # An exact duplicate capture that must be de-duplicated.
    shutil.copyfile(folder / "example_0.png", folder / "example_0_copy.png")
    (folder / "example_0_copy.json").write_text(
        json.dumps({"reasons": ["duplicate"], "battle_id": "hard-battle-0"}),
        encoding="utf-8",
    )
    return folder


def test_run_cycle_promotes_candidate_passing_all_gates(
    tmp_path, detector_files, fake_trainer
):
    dataset = make_dataset(tmp_path / "dataset")
    examples = make_hard_examples(tmp_path / "hard_examples")
    work = tmp_path / "work"
    model = tmp_path / "models" / "vision52"

    report = vc.run_cycle(
        dataset_dir=dataset,
        examples_dir=examples,
        work_dir=work,
        model_dir=model,
        trainer=make_trainer_cmd(fake_trainer, detector_files, "good"),
        promote=True,
        max_latency_ratio=1000.0,
    )

    assert report["ok"] is True
    assert report["action"] == "promoted"
    assert report["promoted"] is True
    assert report["dataset"]["verified_total"] == 4
    assert report["dataset"]["train_images"] == 2
    assert report["dataset"]["valid_images"] == 2
    assert report["dataset"]["holdout_images"] == 10

    # Hard examples were de-duplicated and summarised for the operator.
    hard = report["hard_examples"]
    assert hard["images_scanned"] == 4
    assert hard["near_duplicates_skipped"] == 1
    assert hard["kept"] == 3
    assert hard["village_clusters"] == 2
    assert "items" not in hard
    hard_report = Path(hard["report"])
    assert hard_report.is_file()
    full_hard = json.loads(hard_report.read_text(encoding="utf-8"))
    assert len(full_hard["items"]) == 3
    assert {item["battle_id"] for item in full_hard["items"]} == {"hard-battle-0", "hard-battle-1"}

    # Snapshot was written and the local trainer was invoked with its data.
    snapshot = Path(report["snapshot"]["dir"])
    data_yaml = Path(report["snapshot"]["data_yaml"])
    assert data_yaml.is_file()
    assert data_yaml == snapshot / "data.yaml"
    assert (snapshot / "classes.txt").is_file()
    record = json.loads((work / "candidate" / "trainer_record.json").read_text(encoding="utf-8"))
    assert Path(record["data"]) == data_yaml
    assert Path(record["classes"]) == snapshot / "classes.txt"
    assert Path(record["output"]) == work / "candidate" / vc.MODEL_NAME
    assert record["env"]["VISION_CYCLE_OFFLINE"] == "1"
    assert record["env"]["VISION_CYCLE_DATASET"] == str(snapshot.resolve())
    assert "trained good" in report["trainer"]["stdout_tail"]
    assert report["trainer"]["returncode"] == 0
    assert report["candidate_output"] == str(work / "candidate" / vc.MODEL_NAME)

    # Candidate artifacts were validated and measured against the baseline.
    assert report["candidate_validation"]["replacement_classifiers"] is False
    assert report["baseline"]["images"] == 10
    assert report["candidate"]["images"] == 10
    assert report["candidate"]["precision"] == 1.0
    assert report["candidate"]["recall"] == 1.0
    assert report["candidate"]["matched"] == 20
    assert report["candidate"]["p95_ms"] > 0
    assert report["gates"]["passed"] is True
    assert report["gates"]["reasons"] == []
    assert all(report["gates"]["checks"].values())

    # The candidate was atomically published to the isolated store.
    active = Path(report["active_model_dir"])
    assert active == Path(report["promotion"]["active"])
    assert active == vc.active_model_dir(model)
    assert active.resolve() != model.resolve()
    assert active.parent.parent == (model.parent / "generations").resolve()
    assert vc.sha256_file(active / vc.MODEL_NAME) == vc.sha256_file(detector_files["good"])
    assert vc._history(model) == [report["promotion"]["generation"]]
    assert vc.model_store_status(model)["valid"] is True
    smoke = vc.smoke_model_set(active)
    assert smoke["has_labels_json"] is True
    assert (active / vc.DETAIL_R8_NAME).is_file()
    assert (active / vc.HALL_R8_NAME).is_file()
    # The original seed directory is not modified.
    assert vc.sha256_file(model / vc.MODEL_NAME) == vc.sha256_file(vc.ASSETS_DIR / vc.MODEL_NAME)

    report_file = work / "report.json"
    assert report_file.is_file()
    assert json.loads(report_file.read_text(encoding="utf-8")) == report


def test_run_cycle_rejects_regressing_candidate_and_keeps_baseline(
    tmp_path, detector_files, fake_trainer
):
    dataset = make_dataset(tmp_path / "dataset")
    model = tmp_path / "models" / "vision52"
    vc.init_model_store(model)
    # Make the accurate fixture the active baseline first.
    vc.promote_model(model, detector_files["good"], expected=vc.active_model_dir(model))
    active_before = vc.active_model_dir(model).resolve()
    history_before = vc._history(model)

    work = tmp_path / "work"
    report = vc.run_cycle(
        dataset_dir=dataset,
        work_dir=work,
        model_dir=model,
        trainer=make_trainer_cmd(fake_trainer, detector_files, "wrong"),
        promote=True,
        max_latency_ratio=1000.0,
    )

    assert report["ok"] is True
    assert report["action"] == "rejected"
    assert report["promoted"] is False
    assert "promotion" not in report
    assert report["baseline"]["precision"] == 1.0
    assert report["baseline"]["recall"] == 1.0
    assert report["candidate"]["precision"] == 0.0
    assert report["candidate"]["recall"] == 0.0
    assert report["candidate"]["fp"] == 20
    assert report["candidate"]["fn"] == 20
    assert report["gates"]["passed"] is False
    assert report["gates"]["checks"]["precision"] is False
    assert report["gates"]["checks"]["recall"] is False
    assert report["gates"]["checks"]["latency_p95"] is True
    assert any("precision" in reason.lower() for reason in report["gates"]["reasons"])
    assert any("recall" in reason.lower() for reason in report["gates"]["reasons"])

    # Active generation and history are untouched by a rejected candidate.
    assert vc.active_model_dir(model).resolve() == active_before
    assert vc._history(model) == history_before
    assert report["active_model_dir"] == str(active_before)
    assert (work / "report.json").is_file()


def test_run_cycle_evaluates_without_promoting_when_disabled(
    tmp_path, detector_files, fake_trainer
):
    dataset = make_dataset(tmp_path / "dataset")
    model = tmp_path / "models" / "vision52"
    vc.init_model_store(model)
    work = tmp_path / "work"

    report = vc.run_cycle(
        dataset_dir=dataset,
        work_dir=work,
        model_dir=model,
        trainer=make_trainer_cmd(fake_trainer, detector_files, "good"),
        promote=False,
        max_latency_ratio=1000.0,
        min_precision=0.9,
        min_recall=0.9,
    )

    assert report["ok"] is True
    assert report["action"] == "evaluated"
    assert report["promoted"] is False
    assert report["gates"]["passed"] is True
    assert report["gates"]["thresholds"]["min_precision"] == 0.9
    assert vc.active_model_dir(model).resolve() == model.resolve()
    assert vc._history(model) == []
    assert report["active_model_dir"] == str(model.resolve())
    assert (work / "report.json").is_file()


def test_run_cycle_trainer_and_candidate_failures_leave_store_untouched(
    tmp_path, detector_files, fake_trainer
):
    dataset = make_dataset(tmp_path / "dataset")
    model = tmp_path / "models" / "vision52"

    # A remote trainer is refused before any model store is created.
    with pytest.raises(vc.VisionCycleError, match="network URL"):
        vc.run_cycle(
            dataset_dir=dataset,
            work_dir=tmp_path / "remote-work",
            model_dir=tmp_path / "remote-models" / "vision52",
            trainer="https://example.com/remote-trainer",
        )
    assert not (tmp_path / "remote-models").exists()

    for variant, error_type, message in (
        ("fail", vc.VisionCycleError, "code 7"),
        ("no_output", vc.VisionCycleError, "did not create candidate output"),
        ("bad", vc.ModelValidationError, "names"),
        ("empty", None, "not-promoted"),
    ):
        work = tmp_path / f"work-{variant}"
        kwargs = dict(
            dataset_dir=dataset,
            work_dir=work,
            model_dir=model,
            trainer=make_trainer_cmd(fake_trainer, detector_files, variant),
            promote=True,
            max_latency_ratio=1000.0,
        )
        if error_type is None:
            # An empty detector is valid ONNX but fails all accuracy gates.
            report = vc.run_cycle(**kwargs)
            assert report["action"] == "rejected"
            assert report["promoted"] is False
        else:
            with pytest.raises(error_type, match=message):
                vc.run_cycle(**kwargs)
        assert vc.active_model_dir(model).resolve() == model.resolve()
        assert vc._history(model) == []
        assert vc.model_store_status(model)["valid"] is True


def test_run_cycle_rolls_back_when_promotion_fails(
    tmp_path, detector_files, fake_trainer, monkeypatch
):
    dataset = make_dataset(tmp_path / "dataset")
    model = tmp_path / "models" / "vision52"
    work = tmp_path / "work"
    real_promote = vc.promote_model

    def flaky_promote(base, candidate, *, expected=None):
        real_promote(base, candidate, expected=expected)
        raise RuntimeError("simulated post-publish failure")

    monkeypatch.setattr(vc, "promote_model", flaky_promote)
    report = vc.run_cycle(
        dataset_dir=dataset,
        work_dir=work,
        model_dir=model,
        trainer=make_trainer_cmd(fake_trainer, detector_files, "good"),
        promote=True,
        max_latency_ratio=1000.0,
    )

    assert report["ok"] is False
    assert report["action"] == "rolled_back"
    assert report["promoted"] is False
    assert "simulated post-publish failure" in report["error"]
    assert report["gates"]["passed"] is True
    rollback = report["rollback"]
    assert Path(rollback["restored"]) == model.resolve()
    assert rollback["remaining_history"] == []
    assert report["active_model_dir"] == str(model.resolve())
    assert vc.active_model_dir(model).resolve() == model.resolve()
    assert vc._history(model) == []
    assert vc.model_store_status(model)["valid"] is True
    assert vc.sha256_file(model / vc.MODEL_NAME) == vc.sha256_file(vc.ASSETS_DIR / vc.MODEL_NAME)
    saved = json.loads((work / "report.json").read_text(encoding="utf-8"))
    assert saved == report


# ---------------------------------------------------------------------------
# Command line interface
# ---------------------------------------------------------------------------


def test_cli_examples_validate_status_and_rollback(tmp_path, detector_files, capsys):
    examples = make_hard_examples(tmp_path / "hard_examples")
    out_json = tmp_path / "examples.json"
    assert (
        vc.main(["examples", "--dir", str(examples), "--out", str(out_json)]) == 0
    )
    summary = json.loads(capsys.readouterr().out)
    assert summary["kept"] == 3
    assert summary["near_duplicates_skipped"] == 1
    assert summary["out"] == str(out_json.resolve())
    assert len(json.loads(out_json.read_text(encoding="utf-8"))["items"]) == 3

    dataset = make_dataset(tmp_path / "dataset")
    assert vc.main(["validate", "--dataset", str(dataset)]) == 0
    validated = json.loads(capsys.readouterr().out)
    assert validated["holdout_images"] == 10
    assert validated["verified_total"] == 4

    assert vc.main(["validate", "--dataset", str(tmp_path / "missing")]) == 2
    assert "error:" in capsys.readouterr().err

    model = tmp_path / "models" / "vision52"
    vc.init_model_store(model)
    assert vc.main(["status", "--model-dir", str(model)]) == 0
    status = json.loads(capsys.readouterr().out)
    assert status["valid"] is True
    assert status["history"] == []
    assert status["active"] == str(model.resolve())

    candidate = tmp_path / "candidate"
    candidate.mkdir()
    shutil.copyfile(detector_files["good"], candidate / vc.MODEL_NAME)
    promo = vc.promote_model(model, candidate, expected=model)
    active = Path(promo["active"])
    assert vc.active_model_dir(model).resolve() == active.resolve()

    assert (
        vc.main(
            [
                "rollback",
                "--model-dir",
                str(model),
                "--expected",
                str(active),
            ]
        )
        == 0
    )
    rolled = json.loads(capsys.readouterr().out)
    assert Path(rolled["restored"]) == model.resolve()
    assert vc.active_model_dir(model).resolve() == model.resolve()
    assert vc._history(model) == []

    assert vc.main(["rollback", "--model-dir", str(model)]) == 2
    assert "No previous generation" in capsys.readouterr().err


def test_cli_parser_exposes_expected_commands():
    parser = vc.build_parser()
    subparsers_action = next(
        action
        for action in parser._actions
        if hasattr(action, "choices") and isinstance(action.choices, dict)
    )
    assert set(subparsers_action.choices) == {
        "cycle",
        "examples",
        "validate",
        "status",
        "rollback",
    }
    args = parser.parse_args(
        [
            "cycle",
            "--dataset",
            "data",
            "--work-dir",
            "work",
            "--model-dir",
            "models",
            "--promote",
            "--trainer-arg=--epochs",
            "--trainer-arg=3",
        ]
    )
    assert args.command == "cycle"
    assert args.promote is True
    assert args.trainer_arg == ["--epochs", "3"]
    assert args.min_holdout == vc.MIN_HOLDOUT_IMAGES
    assert args.max_latency_ratio == 1.5
