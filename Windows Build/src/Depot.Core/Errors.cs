namespace Depot.Core;

public class DepotError(string kind, string message) : Exception(message) {
    public string Kind { get; } = kind;
    public override bool Equals(object? o) => o is DepotError e && e.Kind == Kind && e.Message == Message;
    public override int GetHashCode() => HashCode.Combine(Kind, Message);

    public static DepotError SourceMissing(string p) => new("sourceMissing", $"Can’t find the project folder “{p}”. If it’s on an external drive, plug it in.");
    public static DepotError DestinationMissing(string p) => new("destinationMissing", $"Can’t find the submit folder “{p}”. If it’s on an external drive, plug it in.");
    public static DepotError HistoryMissing => new("historyMissing", "This project’s history isn’t in the submit folder. Google Drive may still be syncing. Nothing was changed.");
    public static DepotError HistoryUnreadable => new("historyUnreadable", "This project’s history file can’t be read. Nothing was changed.");
    public static DepotError NewerFormat => new("newerFormat", "This project was submitted with a newer version of Depot.");
    public static DepotError Overlapping => new("overlapping", "The submit folder can’t be inside the project folder, or the other way round.");
    public static DepotError ChangedWhileCopying => new("changedWhileCopying", "The file was being saved during the submit. Submit it again.");
    public static DepotError CopyMismatch => new("copyMismatch", "The copy didn’t match the original, so it was not used.");
    public static DepotError VersionGone => new("versionGone", "This version is no longer kept.");
    public static DepotError BinEmptied => new("binEmptied", "It’s no longer in the bin, so it can’t be brought back.");
    public static DepotError NotSubmitted => new("notSubmitted", "This file has changes that aren’t submitted, so it was left on your PC.");
    public static DepotError StoredCopyMissing => new("storedCopyMissing", "The submitted copy couldn’t be confirmed, so the file was left on your PC.");
    public static DepotError AlreadyHere => new("alreadyHere", "The file on your PC has changes that aren’t submitted, so it was left alone.");
    public static DepotError SubmittingElsewhere(string n) => new("submittingElsewhere", $"{n} is submitting to this project right now. Submit again when it’s done.");
    public static DepotError CheckedOut(string n) => new("checkedOut", $"{n} has this file checked out.");
    public static DepotError NewerInDrive(string? n) => new("newerInDrive", $"{n ?? "Another computer"} submitted a newer version of this file. Look at it, then submit again if you still want yours.");
    public static DepotError HistoryMoved => new("historyMoved", "Another computer submitted at the same time. Submit the rest again.");
    public static DepotError PlaceTaken => new("placeTaken", "There’s already a file in that place, so nothing was moved.");
    public static DepotError NoSpace(long need, long have) => new("noSpace", $"Not enough space. This needs {Text.Bytes(need)} and the drive has {Text.Bytes(have)} free.");
    public static DepotError BadName => new("badName", "Windows can’t use this file name. Rename it on the other computer and submit it again.");
    public static DepotError NoBin => new("noBin", "The Recycle Bin can’t hold this file, so it was left where it is.");
}

/// Problems with Google. `StopsSubmit` marks those that would hit every other file too.
public sealed class DriveError(string kind, string message, int code = 0) : DepotError(kind, message) {
    public int Code { get; } = code;
    public bool StopsSubmit => Kind is not ("checksum" or "refused" or "badKeyFile");
    public static DriveError NotSignedIn => new("notSignedIn", "Sign in to Google Drive first.");
    public static DriveError SignInExpired => new("signInExpired", "Your Google sign-in has ended. Sign in again to keep submitting. Nothing was lost.");
    public static DriveError MissingPermission => new("missingPermission", "Google didn’t give Depot permission to save files. Sign in again and tick the Google Drive box.");
    public static DriveError StorageFull => new("storageFull", "This Google Drive is full.");
    public static DriveError Offline => new("offline", "Can’t reach Google Drive. Check your internet, then submit again. It carries on from where it stopped.");
    public static DriveError Checksum => new("checksum", "The uploaded copy didn’t match the original, so it was not used.");
    public static DriveError SignInCancelled => new("signInCancelled", "Sign-in was not finished.");
    public static DriveError WrongAccount(string want, string have) => new("wrongAccount", $"This project belongs to {want}, but you’re signed in as {have}.");
    public static DriveError BadKeyFile(string m) => new("badKeyFile", m);
    public static DriveError Refused(int code, string m) => new("refused", $"Google Drive refused the request ({code}): {m}", code);
}

public static class Text {
    /// Decimal units like the Mac app and Google Drive, so the same file shows the same size everywhere.
    public static string Bytes(long n) {
        if (n == 0) return "Zero KB";
        if (n < 1000) return n == 1 ? "1 byte" : $"{n} bytes";
        string[] u = ["KB", "MB", "GB", "TB", "PB"]; int[] digits = [0, 1, 2, 2, 2];
        double v = n; var i = -1;
        do { v /= 1000; i++; } while (i < u.Length - 1 && Math.Round(v, digits[i], MidpointRounding.AwayFromZero) >= 1000);
        return Math.Round(v, digits[i], MidpointRounding.AwayFromZero).ToString(digits[i] == 0 ? "0" : digits[i] == 1 ? "0.#" : "0.##") + " " + u[i];
    }
    public static string Files(int n) => n == 1 ? "1 file" : $"{n} files";

    /// Plain words for a problem from Windows itself.
    public static string Say(Exception e) => e switch {
        AggregateException { InnerException: { } i } => Say(i),
        DepotError => e.Message,
        OperationCanceledException => "Stopped.",
        IOException io when (io.HResult & 0xFFFF) is 32 or 33 && OperatingSystem.IsWindows() => "Another app is using this file. Close it there, then try again.",
        IOException io when (io.HResult & 0xFFFF) is 39 or 112 && OperatingSystem.IsWindows() => "The drive is full.",
        FileNotFoundException or DirectoryNotFoundException => "The file is no longer there.",
        UnauthorizedAccessException => "Windows didn’t give permission for this file.",
        PathTooLongException => "The file’s path is too long.",
        _ => e.Message
    };
    /// The order Windows Explorer uses: "act 2" before "act 10".
    public static readonly Comparer<string> Natural = Comparer<string>.Create((a, b) => {
        var c = System.Globalization.CultureInfo.CurrentCulture.CompareInfo.Compare(a, b, System.Globalization.CompareOptions.NumericOrdering | System.Globalization.CompareOptions.IgnoreCase);
        return c != 0 ? c : string.CompareOrdinal(a, b);
    });
}
