"""Create a build-bound manifest for an explicitly installed CLI companion."""

import argparse
import hashlib
import json
import stat
from pathlib import Path


def build_manifest(payload: Path) -> dict:
    if (not payload.is_dir() or payload.is_symlink()
            or getattr(payload.lstat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT):
        raise ValueError("Select an existing, non-symlink CLI publish directory.")
    if not (payload / "changeproof.exe").is_file():
        raise ValueError("The publish directory must contain changeproof.exe.")
    files = []
    seen = set()
    for path in sorted(payload.rglob("*"),
                       key=lambda item: item.relative_to(payload).as_posix().encode("utf-16-be")):
        if path.is_symlink() or getattr(path.lstat(), "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise ValueError("Companion distributions cannot contain links.")
        relative = path.relative_to(payload).as_posix()
        if not path.is_file() or relative == "ChangeProof.Companion.json":
            continue
        if relative.casefold() in seen:
            raise ValueError("Case-insensitive duplicate distribution path.")
        seen.add(relative.casefold())
        with path.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest().upper()
        files.append({"path": relative, "length": path.stat().st_size, "sha256": digest})
    if not files or len(files) > 4096:
        raise ValueError("The companion file inventory exceeds its bound.")
    canonical = "".join(f"{f['path']}\0{f['length']}\0{f['sha256']}\n" for f in files)
    return {
        "schemaVersion": 1,
        "buildId": hashlib.sha256(canonical.encode("utf-8")).hexdigest(),
        "executable": "changeproof.exe",
        "files": files,
    }


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--payload", required=True, type=Path)
    args = parser.parse_args()
    manifest = build_manifest(args.payload)
    encoded = json.dumps(manifest, indent=2, ensure_ascii=True).encode("utf-8") + b"\n"
    if len(encoded) > 1_048_576:
        raise ValueError("The companion manifest exceeds its bound.")
    with (args.payload / "ChangeProof.Companion.json").open("xb") as stream:
        stream.write(encoded)
    print(json.dumps({"buildId": manifest["buildId"], "files": len(manifest["files"])}))


if __name__ == "__main__":
    main()
