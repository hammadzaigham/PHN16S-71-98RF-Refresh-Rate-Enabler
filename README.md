# PHN16S-71-98RF Refresh Rate Enabler

Adds **60, 75, 100, 120, 144, and 165 Hz** to the Acer Predator Helios Neo 16S (PHN16S-71-98RF) built-in screen, while keeping **240 Hz**.

On the Intel graphics chip, Windows lists all seven refresh rates: 240 Hz, 165.02 Hz, 144 Hz, 120 Hz, 100.01 Hz, 75 Hz, and 60 Hz.

![Every refresh rate on the Intel graphics chip](pics/Screenshot%202026-10-22%20201044.png)

Your laptop has two graphics chips: **Intel** (built-in) and **NVIDIA GeForce RTX 5070 Ti** (dedicated). Windows stores screen settings separately for each one, so you set up each graphics chip once.

You need Windows 11 and the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). The app asks for administrator permission. Download [v1.2.0](https://github.com/hammadzaigham/PHN16S-71-98RF-Refresh-Rate-Enabler/releases/tag/v1.2.0).

## How to use

**1 — Pick a graphics chip**

Switch to either the Intel or NVIDIA graphics chip, whichever you want to set up first.

**2 — Add refresh rates**

Click **Add refresh rates**. This saves 60, 75, 100, 120, 144, and 165 Hz for the active graphics chip.

**3 — Restore HDR badge (optional)**

Click **Restore HDR certification** if Windows stops showing the **VESA DisplayHDR True Black 500** badge in Display Settings.

**4 — Apply the changes**

Click **Restart driver**. Your screen will go black for a few seconds and come back with the new refresh rates.

**5 — Repeat for the other graphics chip**

Switch to the other graphics chip, click **Refresh**, click **Add refresh rates** again (and **Restore HDR certification** if needed), then click **Restart driver**.

**6 — Pick your refresh rate**

Open **Windows Settings → System → Display → Advanced display**, choose a refresh rate, and click **Keep changes** if Windows asks.

### Command-line options

- `--stage`: save 60, 75, 100, 120, 144, and 165 Hz for the active graphics chip
- `--restore-hdr`: restore the DisplayHDR True Black 500 badge for the built-in screen
- `--vrr-floor`: optionally apply NVIDIA's `VrrNBFMinOverride` (`240*20833`, off by default so 60 and 75 Hz use native panel timings)
- `--restart`: restart the active graphics driver without changing saved settings
- `--revert`: remove the added refresh rates and restore your previous HDR and VRR settings
- `--force`: replace previously saved refresh rates

## Troubleshooting

**Screen stays black after restarting?**

Press **F8 within 15 seconds** to return to 240 Hz for this session. If you are stuck on a black screen after using NVIDIA, run `fix-nvidia-blackscreen.bat` as administrator to undo the changes and turn the screen back on.

**Want to undo everything?**

Click **Remove override**, then **Restart driver** (or run `remove-override.ps1` as administrator).

**Good to know:**
- At 60 Hz, you may notice slight brightness flicker on some screens because of how the display dims at low brightness.
- Windows may show **165.02 Hz** instead of 165 Hz. This is normal.
- On NVIDIA (driver `32.0.16.2147`), **60 Hz**, **75 Hz**, and **240 Hz** use matching native panel timings, while **100–165 Hz** desktop modes may still report a **240 Hz** active signal raster due to NVIDIA driver VRR handling. On Intel, all seven refresh rates use matching native panel timings.

## NVIDIA

At **60 Hz**, both desktop and screen run at 2560×1600 @ 60 Hz. Smooth frame-sync (VRR) works; Windows Dynamic Refresh Rate is not available at 60 Hz.

![NVIDIA at 60 Hz](pics/Screenshot%202026-10-22%20194718.png)

At **120 Hz**, VRR works from 48–120 Hz, and Windows Dynamic Refresh Rate can be turned on.

![NVIDIA at 120 Hz](pics/Screenshot%202026-10-22%20194724.png)

At **165 Hz**, VRR works from 48–165 Hz, and Windows Dynamic Refresh Rate can be turned on.

![NVIDIA at 165 Hz](pics/Screenshot%202026-10-22%20194741.png)

## Intel

At **60 Hz**, both desktop and screen run at 2560×1600 @ 60 Hz with VRR supported.

![Intel at 60 Hz](pics/Screenshot%202026-10-22%20194823.png)

At **120 Hz**, desktop and screen match at 120 Hz.

![Intel at 120 Hz](pics/Screenshot%202026-10-22%20194834.png)

At **165.02 Hz**, Windows shows 165.02 Hz and both desktop and screen match.

![Intel at 165 Hz](pics/Screenshot%202026-10-22%20194843.png)

---

## Linux Support

A Linux script [`phn16s_refresh_enabler.py`](phn16s_refresh_enabler.py) adds **60, 75, 100, 120, 144, 165, and 240 Hz** on Fedora-based Linux systems.

- Extra refresh rates are applied only when **Intel** is driving the screen (Hybrid mode).
- **NVIDIA-only mode** keeps the factory 240 Hz setting because custom display tables caused a black screen in testing on Linux.
- Clone the full repository (not just the Python file) so the boot helper in `linux/dracut/91preysense-edid` is included.

### How to use on Linux

1. **Preview the detected screen and refresh rates:**
   ```bash
   python3 phn16s_refresh_enabler.py --check
   ```

2. **Install the extra Intel refresh rates:**
   ```bash
   sudo python3 phn16s_refresh_enabler.py --install
   ```
   This saves the custom display file, sets it to load at startup only when Intel is in charge of the built-in screen, leaves NVIDIA settings alone, and updates your startup image.

3. **Restart your laptop.**
   In Hybrid mode, the extra refresh rates will appear in Display Settings. In NVIDIA-only mode, the screen stays at its factory 240 Hz. (To skip the custom display file for one startup, add `rd.preysense.edid=0` to your boot options.)

4. **To undo / uninstall:**
   ```bash
   sudo python3 phn16s_refresh_enabler.py --uninstall
   ```
