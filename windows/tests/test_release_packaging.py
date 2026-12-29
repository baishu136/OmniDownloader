import pytest

from build_release import deduplicate_ffmpeg


@pytest.mark.parametrize("primary, retained", [(b"ffmpeg", False), (b"FFmpeg", True), (None, True)])
def test_only_duplicate_ffmpeg_is_removed(tmp_path, primary, retained):
    internal = tmp_path / "_internal"
    binary = internal / "bin" / "ffmpeg.exe"
    if primary is not None:
        binary.parent.mkdir(parents=True)
        binary.write_bytes(primary)
    fallback = internal / "imageio_ffmpeg" / "binaries" / "ffmpeg-win-x86_64-v7.1.exe"
    fallback.parent.mkdir(parents=True)
    fallback.write_bytes(b"ffmpeg")
    license_file = fallback.with_name("LICENSE")
    license_file.write_bytes(b"ffmpeg")

    deduplicate_ffmpeg(tmp_path)

    assert fallback.exists() == retained
    assert license_file.read_bytes() == b"ffmpeg"
    if primary is not None:
        assert binary.read_bytes() == primary
