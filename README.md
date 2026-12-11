<p align="center">
  <img src="docs/logo.png" width="96" alt="Antedate icon">
</p>

<h1 align="center">Antedate</h1>

<p align="center">Fix your photo and video file dates on Windows to match when they were taken. Free and open source.</p>

<p align="center">
  <a href="https://github.com/ajimolana/antedate/releases/latest"><img src="https://img.shields.io/badge/Download_for_Windows-2b7de9?style=for-the-badge&logo=data:image/svg%2Bxml;base64,PHN2ZyB4bWxucz0naHR0cDovL3d3dy53My5vcmcvMjAwMC9zdmcnIHZpZXdCb3g9JzAgMCAyNCAyNCc+PHBhdGggZmlsbD0nd2hpdGUnIGQ9J00wIDBoMTEuMnYxMS4ySDB6TTEyLjggMEgyNHYxMS4ySDEyLjh6TTAgMTIuOGgxMS4yVjI0SDB6TTEyLjggMTIuOEgyNFYyNEgxMi44eicvPjwvc3ZnPg==" height="36" alt="Download for Windows"></a>
</p>

<p align="center">
  <img src="docs/screenshot.png" width="100%" alt="Antedate window listing photos with their current date, real date taken and how far off each one is">
</p>

A small Windows app that sets the **Date modified** of photos and videos to the date they were actually taken.

When you copy photos from a phone or camera to a PC, Windows often gives them today's date. If you sort or group by Date modified in File Explorer, older photos then appear under **Today** instead of on the day they were taken. Antedate reads the real date stored inside each photo and puts it back on the file.

## Features

- Reads the real date taken from the photo's EXIF data (`DateTimeOriginal`).
- Reads the recording date of videos (MP4, MOV, M4V, 3GP). For iPhone videos it uses the local time and time zone the phone stored. A video counts as correct if its Date modified falls anywhere between the start and end of the recording, since phones save the file when recording stops.
- Handles time zones. Phones store the time zone a photo was taken in (`OffsetTimeOriginal`). The app converts the photo's clock time to the same moment in your PC's time zone. A photo taken at 21:00 WITA on a PC set to WIB gets 20:00, the same moment. The **Found in** column shows the original zone, such as `Photo info (WITA)`, and the row's tooltip shows the clock time where it was taken. Photos without a time zone are treated as taken in your PC's time zone.
- Spots edited copies. Some apps save an edited photo with only the date it was saved, not when it was taken. The app shows these as **Save date** in the **Found in** column, and treats any Date modified on or before that date as correct, since the photo was taken then or earlier.
- If a photo has no date inside it, it uses a date in the file name instead, such as `2026-11-27 203654` or `IMG_20261127_203654`.
- Lists every photo with its current date, its real date taken, and how far off it is, so you can check before changing anything.
- Lets you untick any photo you want to leave as it is.
- Lets you undo the last **Apply** with one click.
- Changes only **Date modified** by default. Tick **Also change Date created** to set Date created as well.
- Can also set each folder's date to the newest photo inside it. Tick **Also change folder dates**.
- Treats a photo as correct if its Date modified is within 2 seconds of the date taken. See [Why are some photos a few seconds off?](#why-are-some-photos-a-few-seconds-off)
- Never changes the photo itself. Only the file's dates are updated.
- Is a single small `.exe` with nothing to install. It runs on Windows 10 and 11.

**Supported formats:**

- Photos: JPG/JPEG, HEIC/HEIF (iPhone), PNG, DNG, TIFF, and TIFF-based RAW files (CR2, NEF, ARW, ORF, RW2, PEF, SRW).
- Videos: MP4, MOV, M4V, 3GP.

## Download

Download `Antedate.exe` from the [Releases](../../releases) page and double-click it.

The app isn't code-signed, so Windows SmartScreen may warn you the first time you run it. Click **More info**, then **Run anyway**. Windows shows this warning for any new app that isn't signed with a paid certificate. It doesn't mean Windows found something wrong.

If you'd rather check first:

- All the code is in this repository. You can build `Antedate.exe` yourself; see [Build from source](#build-from-source).
- Each release lists the SHA-256 hash of `Antedate.exe`. To check your download, run this in PowerShell and compare the result with the hash on the release page:

  ```powershell
  Get-FileHash .\Antedate.exe
  ```

## How to use

1. Add photos in any of these ways:
   - Drag folders, photos, or videos into the window.
   - Click **Add folder...**, choose the folder, and click **Select Folder**. Hold Ctrl to choose several folders at once.
   - Click **Add files...** and select the photos or videos you want.
   - Drag a folder onto `Antedate.exe` to open the app with that folder loaded.
2. Check the list. Photos whose date is wrong are ticked for you. Use **Select all** above the list to tick or untick every photo at once.
3. Click **Apply to N files**. The button shows how many files will change.
4. If you change your mind, click **Undo** next to the result to put the old dates back.

Working with the list:

- When the photos come from more than one folder, the list groups them under a header for each folder, like **Group by Folder** in File Explorer. Click a header to close or open that folder.
- Click a column header to sort by it. Click it again to reverse the order. Sorting works inside each folder.
- Double-click a photo, or press Enter, to open it.
- Right-click a photo to open it, show it in File Explorer, or remove it from the list.
- Press Delete to remove the selected photos from the list. The files on disk are not touched.
- Click **Clear list**, above the list on the right, to empty the whole list. The files on disk are not touched.
- Right-click and choose **Set date...** to type the date yourself, for example for an edited copy that lost its date taken. You can select several files and give them all the same date.
- Right-click and choose **Use date from another file...** to copy the date taken from a photo or video taken at the same time.
- Right-click and choose **Reset to the file's own date** to go back to the date read from the file. Like every other date, a date you choose is only written when you click **Apply**.

Options:

| Option | Where | What it does |
| --- | --- | --- |
| Include subfolders | Toolbar | Also scans folders inside the folders you add. On by default. Turning it on or off updates the list straight away. Subfolders that can't be opened are skipped. |
| Show | Toolbar, on the right | Choose **Files with wrong dates** (default) or **All files**. This only changes what the list shows. |
| Theme | Gear button, top right | **System** (default) follows the light or dark mode set in Windows. **Light** or **Dark** keeps the app in that mode. |
| Also change Date created | Next to the Apply button | Sets Date created to the date taken as well. Off by default. |
| Also change folder dates | Next to the Apply button | Sets the Date modified of each folder that holds the listed photos to the newest date taken among them, so folders sort by when their photos were taken. If **Also change Date created** is ticked, the folder's Date created is set too. Off by default. |

The app remembers these options, the window size, and the last folder you used. They are saved in `%APPDATA%\Antedate\settings.ini`.

Windows sets a folder's Date modified to the current time whenever a file inside it is added, deleted, or renamed. If that happens, add the folder again and click **Apply folder dates**.

### Date modified or Date created?

When Windows copies a file, it sets **Date created** to the day of the copy and keeps the original **Date modified**. Date modified is the date that comes along when a photo is copied, and it's what most people sort by, so by default the app changes only that date.

Tick **Also change Date created** if another program you use sorts by Date created. Keep in mind that Windows resets Date created again the next time the file is copied.

### Why are some photos a few seconds off?

A photo's Date modified is when its file was last written, not when the shutter was pressed. The two are usually a little apart:

- **Phones save a few seconds later.** An iPhone processes each shot (HDR, Deep Fusion, HEIC compression) before it writes the file, so Date modified is often 3 to 15 seconds after the date taken. Several photos can even be written in the same second.
- **Edited photos keep the edit time.** If you crop, filter, or rotate a photo on the phone, the file is written again, so Date modified becomes the time of the edit. That can be minutes or hours after the photo was taken.
- **Small differences are ignored.** EXIF stores whole seconds only, and USB drives and SD cards (FAT32, exFAT) store file times in 2-second steps. So the app treats anything within 2 seconds as correct.

Differences like these aren't errors from copying the files. A copy keeps Date modified as it was. Fixing them is safe either way, and **Undo** puts the old dates back.

## Build from source

You only need Windows. It already includes the .NET Framework 4.x C# compiler.

```
build.bat
```

This creates `Antedate.exe` in the project folder.

## Project structure

```
src/Antedate.cs        App source: date readers (EXIF, HEIC, video), time zones, and the Windows Forms UI
src/app.ico            App icon
src/app.manifest       Tells Windows the app scales itself (sharp text above 100%) and uses the current Windows controls
docs/logo.png          Logo used in this README
docs/screenshot.png    Screenshot used in this README
build.bat              Build script
```

## Author

Made by [Maulana Raji Shofil Fuadi](https://maulworks.vercel.app).

## License

[MIT](LICENSE)
