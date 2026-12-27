#!/usr/bin/env python3
"""
PHN16S-71-98RF Refresh Rate Enabler for Linux
Acer Predator Helios Neo 16S (Samsung ATNA60DL03-0 2560x1600 OLED panel)

Adds native 60, 75, 100, 120, 144, and 165 Hz refresh rate modes via DisplayID 2.0
Type VII timing descriptor extensions in a kernel firmware EDID override.
The override is Intel-only in Hybrid mode. NVIDIA-only keeps the stock EDID.
"""

import os
import sys
import glob
import math
import shutil
import subprocess
import argparse
import re

STAGED_RATES = [60, 75, 100, 120, 144, 165]
FIRMWARE_DIR = "/lib/firmware/edid"
FIRMWARE_FILE = "edid-phn16s.bin"
FIRMWARE_PATH = os.path.join(FIRMWARE_DIR, FIRMWARE_FILE)
# Intel owns eDP-1 in Hybrid; NVIDIA may reuse that name in discrete mode.
DEFAULT_CONNECTORS = ["eDP-1"]


def block_checksum(data, offset):
    s = sum(data[offset:offset + 127]) & 0xFF
    return (256 - s) & 0xFF


def decode_type_vii(x):
    clock = 1 + x[0] + (x[1] << 8) + (x[2] << 16)
    options = x[3]
    h_act = 1 + x[4] + (x[5] << 8)
    h_bl = 1 + x[6] + (x[7] << 8)
    h_fp = 1 + x[8] + ((x[9] & 0x7F) << 8)
    h_sw = 1 + x[10] + (x[11] << 8)
    h_pos = (x[9] & 0x80) != 0
    v_act = 1 + x[12] + (x[13] << 8)
    v_bl = 1 + x[14] + (x[15] << 8)
    v_fp = 1 + x[16] + ((x[17] & 0x7F) << 8)
    v_sw = 1 + x[18] + (x[19] << 8)
    v_pos = (x[17] & 0x80) != 0
    return clock, options, h_act, h_bl, h_fp, h_sw, h_pos, v_act, v_bl, v_fp, v_sw, v_pos


def write_clock(d, khz):
    s = khz - 1
    d[0] = s & 0xFF
    d[1] = (s >> 8) & 0xFF
    d[2] = (s >> 16) & 0xFF


def write_16(d, offset, val):
    s = val - 1
    d[offset] = s & 0xFF
    d[offset + 1] = (s >> 8) & 0xFF


def write_15(d, offset, val, pos):
    s = val - 1
    d[offset] = s & 0xFF
    d[offset + 1] = ((s >> 8) & 0x7F) | (0x80 if pos else 0)


def collect_display_id(edid):
    timings = []
    others = []
    extensions = min(edid[126], (len(edid) // 128) - 1)
    for ext in range(1, extensions + 1):
        origin = ext * 128
        if origin + 128 > len(edid) or edid[origin] != 0x70:
            continue
        length = edid[origin + 2]
        offset = origin + 5
        end = min(offset + length, origin + 127)
        while offset + 3 <= end:
            tag = edid[offset]
            payload = edid[offset + 2]
            if tag == 0 and payload == 0:
                break
            if offset + 3 + payload > end:
                break
            if tag == 0x22:
                count = payload // 20
                for i in range(count):
                    d = bytes(edid[offset + 3 + i * 20 : offset + 3 + (i + 1) * 20])
                    if (d[3] & 0x80) != 0 and d not in timings:
                        timings.append(d)
            else:
                raw = bytes(edid[offset : offset + 3 + payload])
                if raw not in others:
                    others.append(raw)
            offset += payload + 3
    return timings, others


def type_vii_block(descriptors):
    b = bytearray(3 + 20 * len(descriptors))
    b[0] = 0x22
    b[1] = 0x00
    b[2] = 20 * len(descriptors)
    offset = 3
    for d in descriptors:
        b[offset : offset + 20] = d
        offset += 20
    return b


def finish_section(blocks, product_type, extension_count):
    length = sum(len(b) for b in blocks)
    sec = bytearray(128)
    sec[0] = 0x70
    sec[1] = 0x20
    sec[2] = 121  # VESA DisplayID 2.0 in EDID extension block must have section length 121 (0x79)
    sec[3] = product_type
    sec[4] = extension_count
    offset = 5
    for b in blocks:
        sec[offset : offset + len(b)] = b
        offset += len(b)
    s = sum(sec[1:126]) & 0xFF
    sec[126] = (256 - s) & 0xFF
    sec[127] = block_checksum(sec, 0)
    return sec


def build_extension(descriptors, following=0):
    b = bytearray(128)
    b[0] = 0x70
    b[1] = 0x20
    b[2] = 121  # VESA DisplayID 2.0 in EDID extension block must have section length 121 (0x79)
    b[3] = 0x00
    b[4] = following
    b[5] = 0x22
    b[6] = 0x00
    b[7] = 20 * len(descriptors)
    offset = 8
    for d in descriptors:
        b[offset : offset + 20] = d
        offset += 20
    s = sum(b[1:126]) & 0xFF
    b[126] = (256 - s) & 0xFF
    b[127] = block_checksum(b, 0)
    return b


def validate_edid_override(edid_bytes):
    """Verify block dimensions, extension count, and EDID/DisplayID checksums."""
    if len(edid_bytes) < 512 or len(edid_bytes) % 128 != 0:
        raise ValueError("Generated display file has an invalid size.")
    ext_count = edid_bytes[126]
    if ext_count != (len(edid_bytes) // 128) - 1:
        raise ValueError("Display file extension count does not match its size.")
    for blk in range(len(edid_bytes) // 128):
        origin = blk * 128
        if sum(edid_bytes[origin : origin + 128]) & 0xFF != 0:
            raise ValueError(f"Display file block {blk} failed checksum verification.")
        if blk >= 1 and edid_bytes[origin] == 0x70:
            if sum(edid_bytes[origin + 1 : origin + 127]) & 0xFF != 0:
                raise ValueError(f"Display file block {blk} failed DisplayID checksum verification.")


def generate_overridden_edid(source_edid, target_rates=STAGED_RATES):
    timings, others = collect_display_id(source_edid)
    if not timings:
        raise ValueError("No Type VII timings found in EDID")
    native = timings[0]
    clock, options, h_act, h_bl, h_fp, h_sw, h_pos, v_act, v_bl, v_fp, v_sw, v_pos = decode_type_vii(native)
    v_bp = v_bl - v_fp - v_sw

    print(f"Native timing: {clock/1000:.3f} MHz, {h_act}x{v_act}, HTotal={h_act+h_bl}, VTotal={v_act+v_bl} ({(clock * 1000.0) / ((h_act + h_bl) * (v_act + v_bl)):.2f} Hz)")

    added = []
    print("Building extra refresh rates:")
    for hz in target_rates:
        exact = (clock * 1000.0) / ((h_act + h_bl) * hz)
        v_total = int(round(exact))
        actual_hz = (clock * 1000.0) / ((h_act + h_bl) * v_total)
        v_blank = v_total - v_act
        v_front = v_blank - v_sw - v_bp
        d = bytearray(native)
        write_clock(d, clock)
        d[3] = options & 0x7F  # non-preferred
        write_16(d, 12, v_act)
        write_16(d, 14, v_blank)
        write_15(d, 16, v_front, v_pos)
        write_16(d, 18, v_sw)
        added.append(bytes(d))
        print(f"  + {hz} Hz -> actual {actual_hz:.2f} Hz, vTotal={v_total}, vBlank={v_blank}, vFront={v_front}")

    primary = []
    def take(tag):
        for o in others:
            if o[0] == tag:
                primary.append(o)
                break
    take(0x20)
    take(0x21)
    take(0x26)
    primary.append(type_vii_block(timings))
    take(0x81)
    take(0x2B)
    for o in others:
        if o[0] not in (0x20, 0x21, 0x26, 0x81, 0x2B):
            primary.append(o)

    chunks = []
    for i in range(0, len(added), 5):
        chunks.append(added[i : i + 5])

    product_type = source_edid[131] if len(source_edid) > 131 else 0
    block1 = finish_section(primary, product_type, len(chunks))
    extras = [build_extension(chunks[i], len(chunks) - 1 - i) for i in range(len(chunks))]
    block0 = bytearray(source_edid[:128])
    block0[126] = 1 + len(chunks)
    block0[127] = block_checksum(block0, 0)

    result = bytearray()
    result.extend(block0)
    result.extend(block1)
    for e in extras:
        result.extend(e)
    out = bytes(result)
    validate_edid_override(out)
    return out


def find_edp_connector():
    connectors = glob.glob("/sys/class/drm/*-eDP-*/status") + glob.glob("/sys/class/drm/*-eDP*/status")
    for conn in sorted(connectors):
        try:
            with open(conn, "r") as f:
                if f.read().strip() == "connected":
                    dir_name = os.path.dirname(conn)
                    base = os.path.basename(dir_name)
                    conn_name = base.split("-", 1)[1] if "-" in base else base
                    edid_file = os.path.join(dir_name, "edid")
                    if os.path.exists(edid_file):
                        with open(edid_file, "rb") as ef:
                            data = ef.read()
                        if len(data) >= 128:
                            return conn_name, edid_file
        except Exception:
            continue
    return "eDP-1", None


def get_current_kernel():
    res = subprocess.run(["uname", "-r"], stdout=subprocess.PIPE, text=True, check=True)
    return res.stdout.strip()


def install_override(edid_bytes, connectors=DEFAULT_CONNECTORS):
    if os.geteuid() != 0:
        print("Error: Please run this command with sudo.")
        sys.exit(1)

    if list(connectors) != DEFAULT_CONNECTORS:
        raise ValueError("Only Intel eDP-1 is supported on Linux; NVIDIA keeps its factory setting.")
    module_source = os.path.join(os.path.dirname(os.path.abspath(__file__)), "linux", "dracut", "91preysense-edid")
    for name in ("module-setup.sh", "intel-edid.sh"):
        if not os.path.isfile(os.path.join(module_source, name)):
            raise RuntimeError("Missing Linux startup helper files; clone the full repository first.")

    validate_edid_override(edid_bytes)
    os.makedirs(FIRMWARE_DIR, exist_ok=True)
    with open(FIRMWARE_PATH, "wb") as f:
        f.write(edid_bytes)
    with open(FIRMWARE_PATH, "rb") as f:
        if f.read() != edid_bytes:
            raise RuntimeError(f"Verification failed after writing {FIRMWARE_PATH}")
    print(f"Saved and verified {len(edid_bytes)} bytes at {FIRMWARE_PATH}")

    # Clean up any previous single-connector parameter first
    subprocess.run(["grubby", "--update-kernel=ALL", "--remove-args=drm.edid_firmware"], check=False)

    # Install startup helper so extra rates apply only when Intel is driving the screen.
    module_target = "/usr/lib/dracut/modules.d/91preysense-edid"
    os.makedirs(module_target, exist_ok=True)
    for name in ("module-setup.sh", "intel-edid.sh"):
        shutil.copy2(os.path.join(module_source, name), os.path.join(module_target, name))
        os.chmod(os.path.join(module_target, name), 0o755)

    dracut_conf_dir = "/etc/dracut.conf.d"
    os.makedirs(dracut_conf_dir, exist_ok=True)
    dracut_conf_path = os.path.join(dracut_conf_dir, "99-edid-phn16s.conf")
    with open(dracut_conf_path, "w") as f:
        f.write('add_dracutmodules+=" preysense-edid "\n')
        f.write(f'install_items+=" {FIRMWARE_PATH} "\n')
    print(f"Created startup config: {dracut_conf_path}")

    # Keep future kernel updates from inheriting the old unconditional boot option.
    for filename in ("/etc/default/grub", "/etc/kernel/cmdline"):
        if os.path.isfile(filename):
            with open(filename) as f:
                text = f.read()
            text = re.sub(r" ?drm\.edid_firmware=[^\s\"']+", "", text)
            with open(filename, "w") as f:
                f.write(text)
    print("Restricted custom refresh rates to Intel; NVIDIA keeps its factory 240 Hz setting.")

    # Rebuild startup image for current kernel
    kver = get_current_kernel()
    print(f"Updating startup image for Linux {kver}...")
    subprocess.run(["dracut", "-f", "--kver", kver], check=True)
    print("Startup image updated.")
    print("\n[SUCCESS] Extra refresh rates installed for Intel.")
    print("Restart your laptop to use the new refresh rates in Hybrid mode.")


def uninstall_override(connectors=DEFAULT_CONNECTORS):
    if os.geteuid() != 0:
        print("Error: Please run this command with sudo.")
        sys.exit(1)

    print("Removing old boot options...")
    subprocess.run(["grubby", "--update-kernel=ALL", "--remove-args=drm.edid_firmware"], check=False)

    dracut_conf_path = "/etc/dracut.conf.d/99-edid-phn16s.conf"
    if os.path.exists(dracut_conf_path):
        os.remove(dracut_conf_path)
        print(f"Removed {dracut_conf_path}")

    if os.path.exists(FIRMWARE_PATH):
        os.remove(FIRMWARE_PATH)
        print(f"Removed {FIRMWARE_PATH}")

    shutil.rmtree("/usr/lib/dracut/modules.d/91preysense-edid", ignore_errors=True)

    kver = get_current_kernel()
    print(f"Updating startup image for Linux {kver}...")
    subprocess.run(["dracut", "-f", "--kver", kver], check=True)
    print("\n[SUCCESS] Custom refresh rates removed. Factory display settings restored.")


def main():
    parser = argparse.ArgumentParser(description="PHN16S-71-98RF Refresh Rate Enabler for Linux (Intel Hybrid mode)")
    parser.add_argument("--check", action="store_true", help="Check your screen and preview the refresh rates")
    parser.add_argument("--install", action="store_true", help="Install the extra Intel refresh rates")
    parser.add_argument("--uninstall", action="store_true", help="Remove the extra refresh rates and restore factory settings")
    parser.add_argument("--edid-in", help="Optional path to a saved display file")
    parser.add_argument("--connectors", default="eDP-1", help="Intel display name (only eDP-1 is supported)")
    args = parser.parse_args()

    if args.uninstall:
        uninstall_override()
        return

    conn_name, edid_sys_path = find_edp_connector()
    source_path = args.edid_in or edid_sys_path
    if not source_path or not os.path.exists(source_path):
        print("Error: Could not find the built-in screen. Use --edid-in <path> to provide a display file.")
        sys.exit(1)

    target_connectors = [c.strip() for c in args.connectors.split(",") if c.strip()]

    with open(source_path, "rb") as f:
        source_edid = f.read()

    print(f"Detected active screen: {conn_name}")
    print(f"Target display: {', '.join(target_connectors)}")
    print(f"Read {len(source_edid)} bytes from {source_path}")

    custom_edid = generate_overridden_edid(source_edid)
    print(f"Built custom display table: {len(custom_edid)} bytes ({len(custom_edid)//128} blocks)")

    if args.check:
        print("\nScreen check complete. All 6 extra refresh rates are ready.")
        return

    if args.install:
        install_override(custom_edid, target_connectors)
    elif args.uninstall:
        uninstall_override(target_connectors)
    else:
        parser.print_help()


if __name__ == "__main__":
    main()
