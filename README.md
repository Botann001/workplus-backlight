# Workplus Backlight Controller (IP3 ARN39)

Utilitas ringan untuk mengatur timeout lampu latar keyboard (*keyboard backlight*) pada **Advan Workplus 1701** (motherboard **IP3 `ARN39-140H-YD`** / platform yang sama dengan Mechrevo Wujie 14).

## Mengapa Perlu Software Ini?

Pada laptop Advan Workplus (`ARN39-140H-YD`), waktu mati otomatis lampu keyboard dikendalikan langsung oleh **Embedded Controller (EC)**, bukan oleh Windows maupun `OSD.exe`:
- `OSD.exe` bawaan IP3 Tech hanya menampilkan pop-up ikon (`backlight0`, `backlight1`, `backlight2`, Caps Lock, Num Lock, Power Mode).
- Tidak ada pengaturan timeout di Windows.
- Referensi open-source untuk sasis IP3 xN39 (`xuwd1/mechrevo-wujie14-kmod`) menunjukkan bahwa:
  - **EC RAM `0x09`**: tingkat kecerahan backlight (`0x00` = mati, `0x5C` = redup, `0xB8` = terang)
  - **EC RAM `0x34`**: timeout backlight (`0x00` = 30 detik, `0x01` = 1 menit, `0xFF` = **selalu nyala**)

## Pendekatan Keamanan

- **Tanpa `WinRing0` / `InpOutx64`:** Aplikasi ini tidak membawa driver kernel rentan yang diblokir Windows Defender.
- Menggunakan driver open-source bertanda tangan Microsoft **PawnIO** (`StartType = Manual`) dan modul resmi **`deps\LpcACPIEC.bin`** (`PawnIO.Modules` v0.2.12, SHA256 diverifikasi sebelum dimuat).
- **Verifikasi sebelum menulis:** Membaca `EC 0x09` dan `EC 0x34` terlebih dahulu dan memberi peringatan jika nilai tidak cocok dengan pola IP3 xN39.
- **Backup otomatis:** Menyimpan nilai asli ke `ec_backup.txt` sebelum perubahan pertama agar bisa dikembalikan 1 klik.
- **Anti-cheat friendly:** Opsi **Otomatis nonaktifkan PawnIO (`pnputil`) setelah selesai** aktif secara bawaan agar perangkat PnP `ROOT\PAWNIO\0000` dinonaktifkan kembali setelah selesai baca/tulis EC (tidak aktif saat bermain game seperti Valorant/Battlefield). Jika setelah restart `pnputil /enable-device` mengembalikan `exit=1167` (`Disconnected`), aplikasi otomatis menjalankan fallback `pnputil /scan-devices` + `Enable-PnpDevice`. Pengaturan `EC 0x34` tetap tersimpan di chip EC sampai dilakukan *cold boot* / reset EC.
- **Teruji fisik:** Berhasil pada **ADVAN 1701 (Work Plus)**, motherboard **`ARN39-140H-YD`**, BIOS **`6.03`** (`0x09=0xB8`, `0x34`: `0x00` → `0xFF`, lampu keyboard tetap menyala melewati 30 detik).

## Cara Pakai

1. **Cek BIOS dulu (opsional):** Restart dan tekan `F2` / `Del` untuk memastikan apakah BIOS `6.03` punya opsi *Keyboard Backlight Timeout*. Umumnya BIOS OEM Advan tidak menyediakan opsi ini.
2. **Pasang PawnIO (sekali saja):**
   - Jalankan `WorkplusBacklight.exe`, klik **Pasang PawnIO** untuk mengunduh installer resmi dari https://github.com/namazso/PawnIO.Setup/releases/latest
   - Pasang `PawnIO_setup.exe`.
3. **Verifikasi & Terapkan:**
   - Klik **Restart sbg Admin** pada aplikasi.
   - Klik **Baca Status EC** terlebih dahulu untuk memastikan nilai `0x09` dan `0x34` sesuai pola IP3 xN39 (`0x09`: `0x00`/`0x5C`/`0xB8`; `0x34`: `0x00`/`0x01`/`0xFF`).
   - Pilih **Selalu Nyala (0xFF)**, lalu klik **Terapkan Mode**.
4. **Jika setelah shutdown total / baterai habis timeout kembali normal:**
   - Jalankan lagi `WorkplusBacklight.exe` lalu klik **Terapkan Mode**, atau gunakan CLI:
     ```bat
     WorkplusBacklight.exe --set always
     ```
   - CLI ini juga bisa dijadwalkan di Task Scheduler (Run with highest privileges, saat logon) bila diperlukan.
5. **Mode Beat (mengikuti beat lagu via PWM ITE IT5570) & System Tray:**
   - Pada panel **Mode Beat**, pilih mode **Beat (fade)** atau **Pulse (bass)**, atur **Sensitivitas** dan **Min Bright**, lalu klik **Mulai Beat**. Jika aplikasi belum berjalan sebagai Admin, aplikasi otomatis membuka ulang via UAC dengan opsi yang dipilih.
   - Saat Mode Beat berjalan, tombol Minimize (`-`) atau Close (`X`) menyembunyikan aplikasi ke **system tray** agar beat tetap aktif (ikon tray berubah hijau dengan titik status). Klik kanan ikon tray untuk **Buka**, **Berhenti Beat**, atau **Berhenti & Keluar** (selalu memulihkan `DCR1`/`GPCRA1` asli dan menonaktifkan `PawnIO`).

## Perintah CLI

```bat
WorkplusBacklight.exe --info          # Info laptop & status driver (tanpa akses EC)
WorkplusBacklight.exe --status        # Baca EC 0x09 & 0x34 (butuh Admin + PawnIO)
WorkplusBacklight.exe --diag-pwm      # Diagnostik read-only EC ITE IT5570 via LpcIO.bin (tanpa tulis EC)
WorkplusBacklight.exe --test-pwm      # Tes terkontrol PWM ~3,5 dtk & pulihkan GPCRA1/DCR1 asli
WorkplusBacklight.exe --audio-test    # Tes WASAPI loopback & deteksi bass 5 dtk (tanpa Admin/EC)
WorkplusBacklight.exe --beat          # Mode ikuti beat lagu (beat|pulse, Ctrl+C berhenti + restore + off PawnIO)
WorkplusBacklight.exe --beat-gui      # Internal: buka GUI dengan opsi Mode Beat dan langsung mulai (bila Admin)
WorkplusBacklight.exe --set always    # Set EC 0x34 = 0xFF (selalu nyala)
WorkplusBacklight.exe --set 30s       # Set EC 0x34 = 0x00 (30 detik)
WorkplusBacklight.exe --set 1m        # Set EC 0x34 = 0x01 (1 menit)
WorkplusBacklight.exe --restore       # Kembalikan nilai dari ec_backup.txt
WorkplusBacklight.exe --stop-driver   # Nonaktifkan perangkat PawnIO via pnputil
WorkplusBacklight.exe --enable-driver # Aktifkan perangkat PawnIO via pnputil
```

## Membangun Ulang dari Source

```bat
build.bat
```

## Lisensi Dependensi & Catatan Risiko

- `deps\LpcACPIEC.bin` dan `deps\LpcIO.bin` berasal dari rilis resmi `namazso/PawnIO.Modules` v0.2.12 (LGPL-2.1, lihat `deps\COPYING_PawnIO_Modules.txt`).
- Kode sumber upstream: https://github.com/namazso/PawnIO.Modules
- Driver kernel PawnIO (rilis resmi): https://github.com/namazso/PawnIO.Setup/releases/latest
- Referensi peta register EC IP3 `xN39`: https://github.com/xuwd1/mechrevo-wujie14-kmod
- Referensi register PWM EC ITE IT5570E (diagnostik & Mode Beat PWM): https://github.com/joelhkbn/led-beat
- SHA256 `deps\LpcACPIEC.bin`: `C38FD116E7AFF4D1FDB0A494E296BE0A6708E5A22FC72F14587442FB7F8F7906`.
- SHA256 `deps\LpcIO.bin`: `B3896A1CAB0D808FCA31FE2EBCAE045D59DAC690DA87B17C858BB8DA357EB45E`.

> **Peringatan:** Software ini mengakses register Embedded Controller (EC) secara langsung. Hanya diuji pada **Advan Workplus 1701 (`ARN39-140H-YD`, BIOS `6.03`)**. Gunakan atas risiko sendiri dan jangan paksa (`--force`) pada motherboard lain.
