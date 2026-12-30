# Builds the real app, opens it on a Windows desktop, and checks that it runs, stays single and closes.
$ErrorActionPreference = 'Stop'; $out = New-Item -ItemType Directory -Force out; $p = "$env:RUNNER_TEMP\Depot"
dotnet publish src/Depot -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -p:DebugType=none -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o $p -v q --nologo; if ($LASTEXITCODE) { exit 1 }
$env:DEPOT_HOME = "$env:RUNNER_TEMP\home"; $work = New-Item -ItemType Directory -Force "$env:RUNNER_TEMP\Castle\scenes"; 'hello' > "$work\note.txt"; 'x' > "$work\shot.psd"; New-Item -ItemType Directory -Force $env:DEPOT_HOME, "$env:RUNNER_TEMP\store" | Out-Null
$src = "$env:RUNNER_TEMP\Castle".Replace('\', '\\'); $dst = "$env:RUNNER_TEMP\store".Replace('\', '\\')
"[{`"id`":`"$([guid]::NewGuid())`",`"name`":`"Castle`",`"source`":`"$src`",`"destination`":`"$dst`",`"useDrive`":false,`"samePath`":true}]" | Out-File "$env:DEPOT_HOME\projects.json" -Encoding utf8NoBOM
$t = Get-Date; $a = Start-Process "$p\Depot.exe" -PassThru; while ($a.MainWindowTitle -ne 'Depot' -and ((Get-Date) - $t).TotalSeconds -lt 60) { Start-Sleep -Milliseconds 200; $a.Refresh() }
"opened in {0:n1} s: {1}" -f ((Get-Date) - $t).TotalSeconds, $a.MainWindowTitle; Start-Sleep 6
Add-Type -AssemblyName System.Windows.Forms, System.Drawing; $b = [Windows.Forms.Screen]::PrimaryScreen.Bounds; $i = [Drawing.Bitmap]::new($b.Width, $b.Height); [Drawing.Graphics]::FromImage($i).CopyFromScreen($b.Location, [Drawing.Point]::Empty, $b.Size); $i.Save("$out\desktop.png")
$second = Start-Process "$p\Depot.exe" -PassThru; $stayed = !$second.WaitForExit(15000); $a.Refresh(); $bad = @()
if ($a.MainWindowTitle -ne 'Depot') { $bad += 'the window never came' }
if ($a.HasExited) { $bad += 'the app closed by itself' }; if (!$a.MainWindowHandle) { $bad += 'no window' }; if ($stayed) { $bad += 'a second copy kept running' }
if (!(Test-Path 'C:\Depot\Castle\scenes\note.txt')) { $bad += 'the shared path is missing' }; if (Test-Path "$env:DEPOT_HOME\errors.txt") { $bad += Get-Content -Raw "$env:DEPOT_HOME\errors.txt" }
"memory: {0:n0} MB" -f ($a.WorkingSet64 / 1MB); "size: {0:n0} MB" -f ((Get-ChildItem $p -Recurse | Measure-Object Length -Sum).Sum / 1MB)
$a.CloseMainWindow() | Out-Null; if (!$a.WaitForExit(15000)) { $bad += 'the window did not close'; $a.Kill() }
if ($bad) { $bad; exit 1 }; Copy-Item "$p\Depot.exe" $out; (Get-FileHash "$p\Depot.exe").Hash; 'the real app passed'
