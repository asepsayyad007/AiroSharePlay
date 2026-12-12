# AiroSharePlay Wi-Fi Clipboard & iPhone Shortcuts Guide

AiroSharePlay includes two pre-built, **Apple-signed `.shortcut` files** inside the [`shortcuts/`](../shortcuts) folder so you do **not** need to build iOS Shortcuts by hand:

- **`Send to PC.shortcut`** — Sends links, plain text, Messages / SMS bubbles, photos/screenshots, or files from your iPhone/iPad straight to Windows.
- **`Copy from PC.shortcut`** — Copies whatever is currently on your Windows clipboard (or staged in AiroSharePlay) straight to your iPhone/iPad clipboard.

---

## Method A — 1-Minute Setup via QR Code *(Works on Every Windows PC)*

1. Keep your **Windows PC** and **iPhone/iPad** on the **same Wi-Fi network**.
2. Open **AiroSharePlay → Clipboard** on Windows.
3. Point your **iPhone Camera** at the **QR Code** and open the link in Safari.
4. On the mobile web page that opens:
   - **Step 1:** Tap **Copy My PC URL** *(copies your permanent `http://<your-pc>-airo.local:47890/clip` address)*.
   - **Step 2:** Tap **Install Send to PC (.shortcut)** and **Install Copy from PC (.shortcut)** → tap **Allow / Download** → tap the file in Safari’s Downloads (`↓`) → tap **Add Shortcut**.
   - If iPhone asks once during import for your PC Endpoint URL, tap **Paste** so it saves your PC’s address *(pre-set defaults work immediately on matching hostnames)*.
5. **First Run Permission:** The first time you run **Send to PC** or **Copy from PC**, iOS asks *"Allow access to local network?"* / *"Allow sending data to .local?"* → tap **Always Allow**.

---

## Method B — Send Both Shortcuts via AirDrop *(Zero Typing)*

If your Windows PC’s Wi-Fi card supports AirDrop:

1. On your iPhone/iPad, open **Control Center → AirDrop → Everyone for 10 Minutes**.
2. In **AiroSharePlay → Clipboard**, click **Send Shortcuts via AirDrop**.
3. Tap your iPhone when it appears on the **Nearby Drop** radar.
4. Tap **Accept** on your iPhone and choose **Shortcuts** → **Add Shortcut**.

*(No compatible AirDrop Wi-Fi card? Click **Open Shortcuts Folder** in the Clipboard tab and share `Send to PC.shortcut` and `Copy from PC.shortcut` via iCloud Drive, Files, WhatsApp, or Telegram — or simply use Method A above.)*

---

## Everyday Usage & 1-Tap iPhone Tips

### Sending from iPhone → PC
1. Copy **anything** on your iPhone:
   - Website links from Safari / Chrome
   - Text or full messages copied from **Messages** (rich text bubbles decode cleanly on PC)
   - Screenshots (`Copy and Delete`), photos, or PDFs
2. Run **Send to PC**.
3. If **Auto-copy** is enabled in AiroSharePlay Settings *(default On)*, Windows immediately places it in your clipboard (`Ctrl+V` anywhere) and shows links in **Recent Clipboard (Last 5)** — or opens URLs automatically in your browser if **Auto-open incoming links** is On.

### Copying from PC → iPhone
1. Press **`Ctrl+C`** on Windows *(or type/paste something into the Send box on the Clipboard tab and click **Stage for iPhone**)*.
2. Run **Copy from PC** on your iPhone.
3. Paste (`Paste`) anywhere on your iPhone!

### Recommended iPhone 1-Tap Triggers
- **Back Tap *(any iPhone with iOS 14+)*:** *Settings → Accessibility → Touch → Back Tap → Double Tap* (or *Triple Tap*) → choose **Send to PC** / **Copy from PC**.
- **Action Button *(iPhone 15 Pro / 16+)*:** *Settings → Action Button → Shortcut* → choose **Send to PC**.
- **Lock Screen / Control Center *(iOS 18+)*:** Add a **Shortcuts** control right in Control Center or on your Lock Screen!

---

## Understanding Clipboard Settings

Open **AiroSharePlay → Settings → Wi-Fi Clipboard & iOS Shortcuts**:

| Setting | What It Does for Beginners |
| :--- | :--- |
| **Enable Wi-Fi Clipboard** | Runs the LAN clipboard service and announces your `.local` hostname automatically. |
| **Auto-copy incoming mobile clipboard** | Immediately puts anything sent from iPhone onto your Windows clipboard (`Ctrl+V`). |
| **Auto-open incoming links** | Opens `http://` / `https://` links sent from iPhone in your default Windows browser. |
| **Auto-capture PC Ctrl+C copies** | Keeps your latest Windows `Ctrl+C` ready for **Copy from PC**. Turn **Off** if you don’t want Windows copies or screenshots filling **Recent Clipboard (Last 5)**. |
| **Require pairing PIN (`?t=`)** | Keep **Off** for the cleanest permanent URL. Turn **On** if you use untrusted shared Wi-Fi and want every request verified with a PIN. |
| **PC Web Name (`.local`)** | Permanent hostname used in your shortcuts (`<name>.local`) so router IP renewals never break your shortcuts. |
| **Custom iCloud Shortcut Links *(Optional)*** | Only fill these if you share your own modified iCloud Shortcut links — the bundled `.shortcut` files already work without filling these boxes. |

---

## Troubleshooting

- **"Send to PC" couldn't connect to `<pc>.local`:**
  - Make sure AiroSharePlay is running on Windows and both devices are on the same Wi-Fi subnet (not Guest Wi-Fi with AP isolation).
  - First run on iPhone must allow **Local Network** access (*iPhone Settings → Privacy & Security → Local Network → Shortcuts = On*).
  - If your router blocks `.local` multicast DNS (`mDNS`), click **Manual Build / Advanced** in AiroSharePlay’s **Clipboard** tab to view your **LAN IP fallback** (`http://192.168.x.x:47890/clip`).
- **Building the shortcuts manually:**
  - Open **AiroSharePlay → Clipboard → Manual Build / Advanced** (or the **Prefer building shortcuts manually?** section on the Mobile Companion web page) for the exact step-by-step Apple Shortcuts action list (`Get Type → If Type is URL: Text([Clipboard])`).
