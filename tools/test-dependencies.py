#!/usr/bin/env python3
"""Test installer consent with an isolated PATH and fake privilege/package tools."""
import base64
import hashlib
import json
import os
import pathlib
import pty
import select
import shutil
import subprocess
import tempfile
import time

SOURCE = (pathlib.Path(__file__).resolve().parents[1] / "packaging/install.sh").read_text()
TOOLS = "uname tar gzip zstd openssl python3 bash setsid stty xdg-open xprop curl wget".split()


def run_case(distro, manager, expected, answer=None, failure=False, immutable=False, missing_library=None):
    with tempfile.TemporaryDirectory(prefix="flarial-installer-test-") as temp:
        root = pathlib.Path(temp)
        binary = root / "bin"
        system = root / "system"
        binary.mkdir()
        system.mkdir()
        for tool in TOOLS:
            (binary / tool).symlink_to(shutil.which(tool) or "/bin/true")
        (root / "os-release").write_text(distro)
        marker = root / "installed"
        pkg = system / manager
        pkg.write_text('#!/bin/sh\nprintf "%s\\n" "$*" > "$TEST_MARKER"\n' +
                       ('exit 1\n' if failure else '/bin/ln -s /usr/bin/script "$TEST_BIN/script"\n'))
        pkg.chmod(0o755)
        sudo = system / "sudo"
        sudo.write_text('#!/bin/sh\n[ "$1" = -- ] && shift\nexec "$@"\n')
        sudo.chmod(0o755)
        immutable_marker = root / "ostree"
        if immutable:
            immutable_marker.touch()
        script = root / "install.sh"
        fixture = SOURCE[:SOURCE.index("have_lib()")] + 'have_lib() { [ "$1" != "$MISSING_LIBRARY" ]; }\n' + SOURCE[SOURCE.index("need_lib()"):]
        script.write_text(fixture.replace("/etc/os-release", str(root / "os-release"))
                          .replace("/usr/bin/", str(system) + "/")
                          .replace("/run/ostree-booted", str(immutable_marker))
                          .replace("/etc/NIXOS", str(root / "nix")))
        env = {**os.environ, "PATH": str(binary), "TEST_MARKER": str(marker), "TEST_BIN": str(binary),
               "MISSING_LIBRARY": missing_library or "", "SSL_CERT_FILE": str(root / "os-release")}
        if answer is None:
            result = subprocess.run(["/bin/sh", str(script), "--check-dependencies"], env=env,
                                    capture_output=True, text=True, start_new_session=True)
            code, output = result.returncode, result.stdout + result.stderr
        else:
            pid, fd = pty.fork()
            if pid == 0:
                os.execve("/bin/sh", ["sh", str(script), "--check-dependencies"], env)
            output = ""
            sent = False
            deadline = time.monotonic() + 10
            try:
                while time.monotonic() < deadline:
                    if select.select([fd], [], [], 0.1)[0]:
                        try:
                            data = os.read(fd, 65536)
                        except OSError:
                            break
                        if not data:
                            break
                        output += data.decode()
                        if "[y/N]" in output and not sent:
                            os.write(fd, (answer + "\n").encode())
                            sent = True
                else:
                    os.kill(pid, 9)
                    raise AssertionError("installer did not finish")
                _, status = os.waitpid(pid, 0)
                code = os.waitstatus_to_exitcode(status)
            finally:
                os.close(fd)
        assert ("rpm-ostree install util-linux-script" if immutable else expected) in output, output
        if answer == "y" and not immutable:
            assert marker.exists(), output
            assert marker.read_text().strip() == expected.removeprefix("sudo " + manager + " "), output
            assert code == (1 if failure else 0), output
            if not failure:
                assert (binary / "script").exists(), output
                assert "Linux dependencies are ready" in output, output
        else:
            assert code != 0 and not marker.exists(), output
        print("ok", distro.splitlines()[0], "answer=" + str(answer), "failure=" + str(failure), "immutable=" + str(immutable))


run_case("ID=fedora\nVERSION_ID=44\n", "dnf", "sudo dnf install -y util-linux-script")
run_case("ID=fedora\nVERSION_ID=45\n", "dnf", "sudo dnf install -y openssl3-libs util-linux-script", missing_library="libssl.so.3")
run_case("ID=cachyos\n", "pacman", "sudo pacman -S --needed --noconfirm util-linux webkit2gtk-4.1", missing_library="libwebkit2gtk-4.1.so.0")
run_case("ID=fedora\nVERSION_ID=44\n", "dnf", "sudo dnf install -y util-linux-script", "n")
run_case("ID=fedora\nVERSION_ID=44\n", "dnf", "sudo dnf install -y util-linux-script", "y")
run_case("ID=fedora\nVERSION_ID=44\n", "dnf", "sudo dnf install -y util-linux-script", "y", failure=True)
run_case("ID=fedora\nVERSION_ID=44\n", "dnf", "sudo dnf install -y util-linux-script", immutable=True)
run_case('ID=cachyos\nID_LIKE="arch"\n', "pacman", "sudo pacman -S --needed --noconfirm util-linux", "y")
run_case("ID=ubuntu\nID_LIKE=debian\n", "apt-get", "sudo apt-get install -y bsdutils", "y")
run_case('ID=opensuse-tumbleweed\nID_LIKE="suse opensuse"\n', "zypper", "sudo zypper --non-interactive install util-linux", "y")


def check_uninstall():
    with tempfile.TemporaryDirectory(prefix="flarial-uninstall-") as temp:
        root = pathlib.Path(temp)
        launcher = root / "Flarial/Linux/launcher"
        launcher.mkdir(parents=True)
        save = launcher.parent / "game-save"
        save.touch()
        script = root / "install.sh"
        script.write_text(SOURCE)
        env = {"PATH": "/usr/bin:/bin", "HOME": temp, "XDG_DATA_HOME": temp, "XDG_BIN_HOME": temp}

        def uninstall(*args):
            return subprocess.run(["/bin/sh", str(script), "--uninstall", *args], env=env,
                                  stdin=subprocess.DEVNULL, start_new_session=True, capture_output=True).returncode

        assert uninstall("--purge") != 0 and launcher.exists() and save.exists()
        assert uninstall() == 0 and not launcher.exists() and save.exists()
        assert uninstall("--purge", "--yes") == 0 and not save.exists()
        print("ok uninstall preserves data without explicit purge consent")


check_uninstall()


def check_install():
    with tempfile.TemporaryDirectory(prefix="flarial-installer-") as temp:
        root = pathlib.Path(temp)
        script = root / "install.sh"
        script.write_text(SOURCE[:SOURCE.index("check_dependencies()")] + "HAVE_CURL=0\n" +
                          SOURCE[SOURCE.index("TMP=$(mktemp"):])
        package = root / "Flarial.Launcher"
        package.mkdir()
        (package / "Flarial.Launcher").write_text("#!/bin/sh\nexit 0\n")
        key = root / "test.pem"
        public = root / "test.pub"
        subprocess.run(["openssl", "ecparam", "-name", "prime256v1", "-genkey", "-noout", "-out", key], check=True)
        subprocess.run(["openssl", "pkey", "-in", key, "-pubout", "-out", public], check=True)
        data = root / "test data"
        launcher = data / "Flarial/Linux/launcher"
        extra = launcher / "versions" / "keep"
        extra.mkdir(parents=True)
        env = {"PATH": "/usr/bin:/bin", "HOME": temp, "XDG_DATA_HOME": str(data), "XDG_BIN_HOME": str(root / "test bin"),
               "FLARIAL_CDN_BASE": "file://" + temp, "FLARIAL_PUBKEY_FILE": str(public)}

        def install(version, actual=None):
            (package / "version.txt").write_text((actual or version) + "\n")
            archive = root / "Flarial.Launcher.Linux.tar.zst"
            subprocess.run(["tar", "--zstd", "-cf", archive, "-C", root, package.name], check=True)
            sig = subprocess.check_output(["openssl", "dgst", "-sha256", "-sign", key, archive])
            manifest = {"version": version, "sha256": hashlib.sha256(archive.read_bytes()).hexdigest(),
                        "size": archive.stat().st_size, "signature": base64.b64encode(sig).decode()}
            (root / "Flarial.Launcher.Linux.json").write_text(json.dumps(manifest))
            return subprocess.run(["/bin/sh", script], env=env, start_new_session=True, text=True, capture_output=True)

        v1, v2 = "2026.1.1.0001", "2026.1.1.0002"
        first = install(v1)
        assert first.returncode == 0, first.stderr
        rejected = install(v2, v1)
        assert rejected.returncode and "archive version" in rejected.stderr, rejected.stderr
        assert (launcher / "current/version.txt").read_text().strip() == v1
        (launcher / "current.new").symlink_to("missing")
        second = install(v2)
        assert second.returncode == 0, second.stderr
        assert install(v2).returncode == 0
        assert (launcher / "current/version.txt").read_text().strip() == v2
        assert (launcher / "previous/version.txt").read_text().strip() == v1 and extra.exists()
        assert (root / "test bin/flarial-launcher").is_file()
        print("ok signed install, version mismatch, update and reinstall")


check_install()
