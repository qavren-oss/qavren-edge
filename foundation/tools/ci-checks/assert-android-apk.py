"""Check ONNX native dependencies in a signed APK. Run with --self-test or an APK path."""
import pathlib
import re
import shutil
import subprocess
import sys
import tempfile
import unittest
import zipfile


LIBRARY = re.compile(r"^lib/([^/]+)/([^/]+\.so)$")
NEEDED = re.compile(r"\(NEEDED\).*?\[([^]]+)\]")
FORBIDDEN = {"libc.so.6", "libpthread.so.0", "libdl.so.2"}
REQUIRED = {"libonnxruntime.so", "libonnxruntime-genai.so"}


def read_needed(data):
    with tempfile.TemporaryDirectory() as directory:
        library = pathlib.Path(directory) / "library.so"
        library.write_bytes(data)
        result = subprocess.run(
            [shutil.which("readelf") or shutil.which("llvm-readelf") or "readelf", "-d", str(library)],
            check=True, text=True, capture_output=True
        )
    needed = NEEDED.findall(result.stdout)
    if not needed:
        raise ValueError("readelf found no NEEDED entries")
    return needed


def check(apk, inspect=read_needed):
    problems = []
    abis = set()
    found = {}
    with zipfile.ZipFile(apk) as archive:
        names = archive.namelist()
        for name in names:
            parts = name.split("/")
            if len(parts) == 3 and parts[0] == "lib" and parts[1] and parts[2]:
                abis.add(parts[1])
            match = LIBRARY.fullmatch(name)
            if not match or not match[2].startswith("libonnxruntime"):
                continue
            abi, library = match.groups()
            if name in found:
                problems.append(f"duplicate entry: {name}")
                continue
            found[name] = True
            try:
                needed = inspect(archive.read(name))
                print(f"{name}: NEEDED {', '.join(needed)}")
                for dependency in needed:
                    if dependency in FORBIDDEN or dependency.startswith("ld-linux"):
                        problems.append(f"{name} needs {dependency}")
            except (OSError, ValueError, subprocess.CalledProcessError) as error:
                problems.append(f"{name}: readelf failed: {error}")
        if not abis:
            problems.append("APK contains no native ABIs")
        for abi in sorted(abis):
            for library in sorted(REQUIRED):
                if f"lib/{abi}/{library}" not in found:
                    problems.append(f"missing lib/{abi}/{library}")
    for problem in problems:
        print(f"ERROR: {problem}", file=sys.stderr)
    return not problems


class CheckTests(unittest.TestCase):
    def test_good_bad_and_missing(self):
        with tempfile.TemporaryDirectory() as directory:
            apk = pathlib.Path(directory) / "test.apk"

            def make_apk(entries):
                with zipfile.ZipFile(apk, "w") as archive:
                    for name, content in entries.items():
                        archive.writestr(f"lib/x86_64/{name}", content)

            def inspect(data):
                return ["libc.so.6"] if data == b"bad" else ["libc.so"]

            make_apk({"libonnxruntime.so": b"good", "libonnxruntime-genai.so": b"good"})
            self.assertTrue(check(apk, inspect))
            make_apk({"libonnxruntime.so": b"bad", "libonnxruntime-genai.so": b"good"})
            self.assertFalse(check(apk, inspect))
            make_apk({"libonnxruntime.so": b"good"})
            self.assertFalse(check(apk, inspect))

    def test_other_abi_requires_both_libraries(self):
        with tempfile.TemporaryDirectory() as directory:
            apk = pathlib.Path(directory) / "test.apk"
            with zipfile.ZipFile(apk, "w") as archive:
                archive.writestr("lib/x86_64/libonnxruntime.so", b"good")
                archive.writestr("lib/x86_64/libonnxruntime-genai.so", b"good")
                archive.writestr("lib/arm64-v8a/libother.so", b"other")
            self.assertFalse(check(apk, lambda _: ["libc.so"]))


if __name__ == "__main__":
    if sys.argv[1:] == ["--self-test"]:
        unittest.main(argv=[sys.argv[0]])
    elif len(sys.argv) == 2:
        try:
            sys.exit(0 if check(sys.argv[1]) else 1)
        except (OSError, zipfile.BadZipFile) as error:
            sys.exit(f"ERROR: {error}")
    else:
        sys.exit(f"Usage: {sys.argv[0]} <signed.apk> | --self-test")
