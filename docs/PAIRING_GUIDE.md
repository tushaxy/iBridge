# iBridge Device Pairing & Connectivity Guide

## 1. Wireless Pairing (Local Wi-Fi)
1. Ensure your Windows PC and iPhone are connected to the **same local Wi-Fi network** (guest/AP-isolated networks block mDNS multicast).
2. Open **iBridge** on Windows (`My Devices`) and **iBridge Companion** on your iPhone.
3. On first launch on iPhone, allow **Local Network** permission when prompted (`Settings > Privacy & Security > Local Network > iBridge`).
4. In Windows `My Devices`, select your discovered iPhone and click **Start Pairing**.
5. Read the **6-digit one-time PIN** displayed in iBridge Companion (valid 120 seconds) and enter it in Windows, then click **Verify PIN & Connect**.
6. Once paired, both devices pin each other's P-256 `SPKI` SHA-256 certificate fingerprints. Future connections authenticate automatically over mutual TLS 1.3 without re-entering a PIN.

## 2. Wired USB Connectivity (Apple Mobile Device Service)
1. Install **Apple Devices** (Microsoft Store) or **iTunes for Windows** so `Apple Mobile Device Service` (`usbmuxd` on `127.0.0.1:27015`) is running.
2. Connect your iPhone via USB-C or Lightning cable and unlock the iPhone.
3. When prompted on the iPhone screen, tap **Trust** and enter your iPhone passcode.
4. Click **Scan Now** in `My Devices` to detect the USB connection and inspect available Apple MobileSync backups.

## 3. Troubleshooting
- **Device Not Detected**: Verify both devices are on the same private subnet and allow `iBridge.App.exe` on Private Networks in Windows Defender Firewall.
- **Pairing Locked Out**: Wait 60 seconds after 5 failed PIN attempts, rotate the PIN on the iPhone, and initiate a new pairing session.
- **Missing Photos/Contacts**: Grant permissions in iPhone `Settings > iBridge`.
