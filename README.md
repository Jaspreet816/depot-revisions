# Depot Revisions

Version history for video, 3D and other project folders, stored in your own Google Drive.

![Depot showing the changed files in a project](docs/depot.png)

Depot Revisions (the app is called Depot on your Mac) watches a project folder on your Mac and shows what you added, updated or marked for delete. Nothing uploads until you press Submit. It keeps a limited number of older versions, so you can go back without filling your Drive. It's inspired by Perforce, but needs no server.

## Install

You need macOS 14 or later and a Mac with Apple silicon.

1. Download the zip from [Releases](../../releases/latest), open it and move Depot to Applications.
2. Open Depot. It isn't notarized by Apple, so macOS may block it the first time. If it does, go to System Settings > Privacy & Security and click Open Anyway.
3. Connect Google Drive (below), or choose any folder or drive to submit to instead.

## Connect Google Drive

For now, each person uses their own free Google Cloud key:

1. In [Google Cloud](https://console.cloud.google.com), create a project and turn on the Google Drive API.
2. Set up the Google sign-in screen, choose External, and add yourself as a test user.
3. Create an OAuth client of type Desktop app and download its JSON key file. Keep this file private.
4. In Depot, click Connect Google Drive, choose the key file and sign in.

While your Google project is in Testing mode, Google asks you to sign in again every 7 days.

## How it works

- **Changes:** files Added, Updated or Marked for delete since the last submit. Updates by itself.
- **Submit…:** opens a menu to tick files and add a note. Copies them, checks each copy. Unticked files stay in Changes.
- **Revert…:** opens a menu to tick files and put them back to the last submitted version, after a confirmation. Edited copies go to the Trash.
- **Files:** every submitted file, for ticked files or a whole folder (right-click).
  - *Get Latest* downloads the submitted version. Greyed out as "Up to Date" when the Mac has it. Never replaces unsubmitted edits.
  - *Mark for Delete* deletes the file and all its versions from the Mac and Drive at the next submit. They wait in Google Drive's bin, where *Bring Back* returns them, until Google empties it after 30 days or you do. In any other submit folder they wait in `Deleted`, and go to the Trash at the first submit after 30 days.
  - *Remove from Workspace* (right-click) keeps files in Drive only.
- Every list shows folders and subfolders as a tree with connecting lines, inside one top folder named after the project. Files come first, then subfolders. Click a folder to close or open it.
- **History:** every submit. Restore brings a version back without replacing anything.

Google Drive: Depot uploads directly, using your own Google Cloud key file (Desktop app, `drive.file` permission). The key and sign-in are kept in the Keychain. Files go to `Depot/<project>` in Drive.

In the submit location, each project has `Current` (latest files), `Old versions` (replaced files) and its history (`Depot history.json`, or a hidden `.depot` folder). Don't edit those by hand.

## Build

Build: `scripts/build.sh`. Tests: `scripts/test.sh`.

## License

[MIT](LICENSE)
