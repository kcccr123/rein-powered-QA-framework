from pathlib import Path

from qa_framework.platform.config import DAGConfig
from qa_framework.platform.preparation import conversion_key, prepare_cached


def converter(model: str, output: Path, calls: list):
    def convert():
        calls.append(output)
        output.mkdir()
        artifact = output / "model-0001.sentis"
        artifact.write_bytes(b"converted " + Path(model).read_bytes())
        return {model: artifact}
    return convert


# convert once with a cache -> second run copies the cached model without converting -> new ONNX bytes convert again
def test_cache_skips_repeat_conversions(tmp_path):
    model = tmp_path / "policy.onnx"
    model.write_bytes(b"weights v1")
    config = DAGConfig([], 1, tmp_path, tmp_path / "Unity.exe", conversion_cache=tmp_path / "cache")
    calls = []

    first, first_cached = prepare_cached(config, tmp_path / "run1", str(model), converter(str(model), tmp_path / "run1", calls))
    second, second_cached = prepare_cached(config, tmp_path / "run2", str(model), converter(str(model), tmp_path / "run2", calls))

    assert (first_cached, second_cached) == (False, True)
    assert calls == [tmp_path / "run1"]
    assert second[str(model)].parent == tmp_path / "run2"
    assert second[str(model)].read_bytes() == b"converted weights v1"
    assert not list((tmp_path / "cache").glob("*.partial"))

    model.write_bytes(b"weights v2")
    third, third_cached = prepare_cached(config, tmp_path / "run3", str(model), converter(str(model), tmp_path / "run3", calls))
    assert not third_cached
    assert third[str(model)].read_bytes() == b"converted weights v2"


# no cache configured -> every run converts and nothing is stored
def test_without_cache_always_converts(tmp_path):
    model = tmp_path / "policy.onnx"
    model.write_bytes(b"weights")
    config = DAGConfig([], 1, tmp_path, tmp_path / "Unity.exe")
    calls = []
    for run in ("run1", "run2"):
        _, cached = prepare_cached(config, tmp_path / run, str(model), converter(str(model), tmp_path / run, calls))
        assert not cached
    assert len(calls) == 2


# a different Editor must not reuse another Editor's conversion
def test_key_depends_on_editor(tmp_path):
    model = tmp_path / "policy.onnx"
    model.write_bytes(b"weights")
    assert conversion_key(model, Path("A/6000.3.4f1/Unity.exe")) != conversion_key(model, Path("A/6000.4.0f1/Unity.exe"))
