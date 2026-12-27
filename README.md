# PHN16S-71-98RF Refresh Rate Enabler

Adds 60, 75, 100, 120, 144, and 165 Hz on the Acer Predator Helios Neo 16S (PHN16S-71-98RF).

On the Intel GPU, Windows lists every mode: 240 Hz, 165.02 Hz, 144 Hz, 120 Hz, 100.01 Hz, 75 Hz, and 60 Hz.

![Every refresh rate on the Intel GPU](pics/Screenshot%202026-10-22%20201044.png)

The laptop has an Intel GPU and an NVIDIA GeForce RTX 5070 Ti Laptop GPU. Add the rates once for each GPU.

You need Windows 11 and the .NET 10 desktop runtime. The app asks for administrator approval. Download [v1.2.0](https://github.com/hammadzaigham/PHN16S-71-98RF-Refresh-Rate-Enabler/releases/tag/v1.2.0).

## How to use

**1 — Select your GPU**

Switch to the either the Intel or NVIDIA GPU, whichever you want to set up first.

**2 — Add refresh rates**

Click **Add refresh rates**. This adds 60, 75, 100, 120, 144, and 165 Hz.

**3 — Restore HDR certification (optional)**

Click **Restore HDR certification** to restore the official **VESA DisplayHDR True Black 500** certification badge in Windows Display Settings on both Intel and NVIDIA.

**4 — Apply the changes**

Click **Restart driver**. The screen may briefly turn black.

**5 — Repeat for the other GPU**

Switch to the other GPU, then click **Refresh**. Click **Add refresh rates** again (and **Restore HDR certification**), and click **Restart driver** again.

**6 — Choose a refresh rate**

Open **Windows Settings → System → Display → Advanced display**. Choose a refresh rate, and confirm if Windows asks.

### Command-line options

- `--stage`: stage the refresh rates (60, 75, 100, 120, 144, 165 Hz) on the active GPU (does not modify HDR certification)
- `--restore-hdr`: optionally restore VESA DisplayHDR True Black 500 certification for the internal OLED panel
- `--restart`: restart the active display driver without modifying registry overrides
- `--revert`: remove staged EDID overrides (Intel and NVIDIA) and restore backed-up NVIDIA VRR floor and HDR registry values
- `--force`: replace an existing override


## Troubleshooting

**Screen stays black?**

Press **F8 within 15 seconds** of restarting the driver. That restores 240 Hz for this session. The saved rates remain, so you can restart the driver again later.

**Want to undo the changes?**

Click **Remove override**, then **Restart driver**.

At 60 Hz, brightness can flicker a little because of the panel's PWM dimming. Windows may show **165.02 Hz** instead of 165 Hz. That is expected.

## NVIDIA

60 Hz. The desktop mode and the active signal are both 2560×1600 at 60 Hz. Variable refresh rate is supported. Dynamic refresh rate is not available at 60 Hz.

![NVIDIA at 60 Hz](pics/Screenshot%202026-10-22%20194718.png)

120 Hz. The desktop mode and the active signal are both 120 Hz. Variable refresh rate covers 48–120 Hz, and Dynamic refresh rate can be turned on.

![NVIDIA at 120 Hz](pics/Screenshot%202026-10-22%20194724.png)

165 Hz. The desktop mode and the active signal are both 165 Hz. Variable refresh rate covers 48–165 Hz, and Dynamic refresh rate can be turned on.

![NVIDIA at 165 Hz](pics/Screenshot%202026-10-22%20194741.png)

## Intel

60 Hz. The desktop mode and the active signal are both 2560×1600 at 60 Hz. Variable refresh rate is supported by the driver.

![Intel at 60 Hz](pics/Screenshot%202026-10-22%20194823.png)

120 Hz. The desktop mode and the active signal are both 120 Hz.

![Intel at 120 Hz](pics/Screenshot%202026-10-22%20194834.png)

165.02 Hz. Windows shows 165.02 Hz. The desktop mode and the active signal match.

![Intel at 165 Hz](pics/Screenshot%202026-10-22%20194843.png)


---

## Linux Support

A Linux port [`phn16s_refresh_enabler.py`](phn16s_refresh_enabler.py) is included to enable **60, 75, 100, 120, 144, 165, and 240 Hz** on Linux kernels via DRM EDID firmware override.

Extra rates apply only in **Hybrid / iGPU mode** (`eDP-1` via Intel).
**NVIDIA GPU Only** retains the original panel EDID and native 240 Hz mode.
The custom EDID caused a black display on the tested NVIDIA-only configuration.

Clone the complete repository, including `linux/dracut/91preysense-edid`; the
Python script alone is not sufficient. This installer requires Fedora-style
`grubby` and `dracut`.

### How to use on Linux

1. **Check detected panel and calculate timings:**
   ```bash
   python3 phn16s_refresh_enabler.py --check
   ```

2. **Install the extra Intel refresh rates:**
   ```bash
   sudo python3 phn16s_refresh_enabler.py --install
   ```
   This:
   - Generates the multi-block DisplayID 2.0 EDID firmware (`/lib/firmware/edid/edid-phn16s.bin`).
   - Removes unconditional `drm.edid_firmware` boot arguments.
   - Installs an early-boot dracut hook that enables the override only when Intel is the PCI boot display.
   - Leaves NVIDIA driver settings unchanged; they are separate from the Intel refresh-rate patch.
   - Rebuilds your initramfs via `dracut`.

3. **Reboot your system.**
   In Hybrid mode, the extra rates should appear in display settings. In NVIDIA-only mode, the panel uses its stock 240 Hz timing. Automatic Intel selection still needs verification after the first Hybrid boot.

4. **To revert / uninstall:**
   ```bash
   sudo python3 phn16s_refresh_enabler.py --uninstall
   ```

### Intel-only Linux override

The Linux installer now selects the override during early boot only when Intel
is the PCI boot display. It applies to Intel eDP-1 in Hybrid; NVIDIA-only uses
its original EDID and native 240 Hz mode. NVIDIA connector numbers change across
MUX modes, so unconditional eDP-1/eDP-2 kernel arguments are removed. Unknown
boot-display ownership falls back to stock EDID. The dracut module is retained
for future kernel builds. Add `rd.preysense.edid=0` for a one-boot bypass.
