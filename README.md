# Depot Revisions

Version history for video, 3D and other project folders, stored in your own Google Drive.

![Depot showing the changed files in a project](docs/depot.png)

Depot Revisions (the app itself is called Depot) runs on Mac and Windows. It watches a project folder on your computer and shows what you added, updated or marked for delete. Nothing uploads until you press Submit. It keeps a limited number of older versions, so you can go back without filling your Drive. It's inspired by Perforce, but needs no server.

## Install

### Mac

You need macOS 14 or later and a Mac with Apple silicon.

1. Download the Mac zip from [Releases](../../releases/latest), open it and move Depot to Applications.
2. Open Depot. It isn't notarized by Apple, so macOS may block it the first time. If it does, go to System Settings > Privacy & Security and click Open Anyway.

### Windows

You need 64-bit Windows 10 or 11. The Windows version is new and hasn't had much real use yet, so try it on a copy of a project first.

1. Download the Windows zip from [Releases](../../releases/latest), right-click it and choose Extract All.
2. Put `Depot.exe` in any folder and open it. There is no installer. It isn't signed, so Windows may show a blue warning the first time. If it does, click More info, then Run anyway.

Then connect Google Drive (below), or choose any folder or drive to submit to instead.

## Connect Google Drive

For now, each person uses their own free Google Cloud key:

1. In [Google Cloud](https://console.cloud.google.com), create a project and turn on the Google Drive API.
2. Set up the Google sign-in screen, choose External, and add yourself as a test user.
3. Create an OAuth client of type Desktop app and download its JSON key file. Keep this file private.
4. In Depot, click Connect Google Drive, choose the key file and sign in.

While your Google project is in Testing mode, Google asks you to sign in again every 7 days.

## How it works

- **Changes:** files Added, Updated, Moved, Renamed or Marked for delete since the last submit. Updates by itself.
- **Fast with many small files:** up to 24 upload at once. If Google asks Depot to slow down, it drops to 4.
- **Submit…:** opens a menu to tick files and add a note. Copies them, checks each copy. Unticked files stay in Changes.
- **Moved and Renamed:** a file with the same contents in another folder or under another name. It keeps all its versions, and Submit moves it in Drive without uploading it again. A file that was moved and also edited counts as a new file.
- **Revert…:** opens a menu to tick files and put them back to the last submitted version, after a confirmation. Edited copies go to the Trash. Moved files go back to their old place.
- **Files:** every submitted file, for ticked files or a whole folder (right-click).
  - *Get Latest* downloads the submitted version. Greyed out as "Up to Date" when the computer has it. Never replaces unsubmitted edits.
  - *Mark for Delete* deletes the file and all its versions from the computer and Drive at the next submit. They wait in Google Drive's bin, where *Bring Back* returns them, until Google empties it after 30 days or you do. In any other submit folder they wait in `Deleted`, and go to the Trash at the first submit after 30 days.
  - *Remove from Workspace* (right-click) keeps files in Drive only.
- Every list shows folders and subfolders as a tree with connecting lines, inside one top folder named after the project. Files come first, then subfolders. Click a folder to close or open it.
- **History:** every submit, with a search by number (`#11`), note or file name. Restore brings a version back without replacing anything.

### More than one computer

Sign in to the same Google account on each, using a key file from the same Google Cloud project.

- **New in Drive:** files another computer submitted. They are never part of your submit. *Get Latest* downloads them.
- **Moved in Drive:** files another computer moved or renamed. *Get Latest* moves your copy too, without downloading it.
- **Deleted in Drive:** files another computer deleted. Your copy stays until you choose.
- **Check Out** (optional): no other computer can submit that file until you submit it or undo the check out. *Take Over…* moves a check out to your computer.
- **Edited on both:** you and another computer changed the same file. It is unticked until you decide, and the other version is kept as an older version.
- Only one computer submits to a project at a time.
- **Google accounts:** click your email at the bottom left. Each account has its own window and projects. *Log Out All Computers…* is in *Account and Computers…*.

Google Drive: Depot uploads directly, using your own Google Cloud key file (Desktop app, `drive.file` permission). The key and sign-in are kept in the Keychain on Mac, and encrypted for your Windows account on Windows. Files go to `Depot/<project>` in Drive.

In the submit location, each project has `Current` (latest files), `Old versions` (replaced files) and its history (`Depot history.json`, or a hidden `.depot` folder). Don't edit those by hand.

## Build

Mac: `scripts/build.sh` builds the app and `scripts/test.sh` runs the tests.

Windows: see [Windows Build](Windows%20Build).

## License

[MIT](LICENSE)
