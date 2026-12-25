# Installs the finished setup like a user would, uses it, drags a real file onto the ring, and removes it again.
#   windows\try-installer.ps1 -Setup windows\out\Kumquat-1.1.0-Windows-Setup.exe
# Meant for a clean machine (CI): it moves the mouse and removes Kumquat from this PC.
param([Parameter(Mandatory)][string]$Setup, [string]$Picture = "drag.png")
$ErrorActionPreference = "Stop"
function Check($ok, $what) { if (-not $ok) { throw "FAILED: $what" }; Write-Host "ok  $what" }
$picturePath = Join-Path (Get-Location) $Picture
$app = "$env:LOCALAPPDATA\Programs\Kumquat"
$work = Join-Path $env:TEMP ("kumquat-try-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
# A name with a space and an accent, like real folders have.
$try = Join-Path $work ("my files " + [char]0xF1)
$env:KUMQUAT_HOME = Join-Path $work "home"
New-Item $try, $env:KUMQUAT_HOME -ItemType Directory | Out-Null
[IO.File]::WriteAllText("$env:KUMQUAT_HOME\settings.json", '{"Onboarded":true,"CheckForUpdates":false}')

$setupRun = Start-Process $Setup "/VERYSILENT /SUPPRESSMSGBOXES" -Wait -PassThru
Check ($setupRun.ExitCode -eq 0 -and (Test-Path "$app\KumquatApp.exe")) "installs"
Check ([Environment]::GetEnvironmentVariable("Path", "User") -like "*$app*") "adds the command to PATH"

$k = "$app\kumquat.exe"
[IO.File]::WriteAllText("$try\a.md", "# Title`n`nHello`n")
& $k convert "$try\a.md" --to pdf;              Check (Test-Path "$try\a.pdf") "Markdown to PDF"
& $k convert "$try\a.md" --to docx;             Check (Test-Path "$try\a.docx") "Markdown to Word"
& $k tool watermark "$try\a.pdf" --text "TEST"; Check (@(Get-ChildItem $try -Filter *.pdf).Count -eq 2) "watermark"
& $k tool zip "$try\a.md";                      Check (Test-Path "$try\a.zip") "zip"
$found = & $k find a.docx $try | Out-String;    Check ($found -like "*a.docx*") "find"
Check (-not (Get-ChildItem $try -Force -Filter ".kq-*")) "leaves nothing behind"

# The gesture: press on a file, move, tap Shift, drop on the top slice (JPG).
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$image = New-Object Drawing.Bitmap 200, 120
[Drawing.Graphics]::FromImage($image).Clear([Drawing.Color]::Orange)
$image.Save("$try\photo.png")
$image.Dispose()
$running = Start-Process "$app\KumquatApp.exe" -PassThru
Start-Sleep 6
Check (-not $running.HasExited) "the app keeps running"
Add-Type -ReferencedAssemblies System.Windows.Forms, System.Drawing @"
using System; using System.Drawing; using System.Threading; using System.Windows.Forms; using System.Runtime.InteropServices;
public static class Gesture {
  [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
  [DllImport("user32.dll")] static extern void mouse_event(uint f, int x, int y, uint d, IntPtr e);
  [DllImport("user32.dll")] static extern void keybd_event(byte k, byte s, uint f, IntPtr e);
  static void Move(int x, int y) { var b = Screen.PrimaryScreen.Bounds; mouse_event(0x8001, x * 65536 / b.Width + 1, y * 65536 / b.Height + 1, 0, IntPtr.Zero); Thread.Sleep(25); }
  public static string Result = "no drag started";
  public static void Run(string file, string picture) {
    SetProcessDPIAware();
    var b = Screen.PrimaryScreen.Bounds;
    int x = b.Width / 2, y = b.Height / 2;
    var form = new Form { FormBorderStyle = FormBorderStyle.None, StartPosition = FormStartPosition.Manual, Bounds = new Rectangle(x - 60, y - 60, 120, 120), TopMost = true, BackColor = Color.SteelBlue, ShowInTaskbar = false };
    form.MouseDown += (s, e) => { Result = form.DoDragDrop(new DataObject(DataFormats.FileDrop, new[] { file }), DragDropEffects.Copy).ToString(); };
    form.Shown += (s, e) => new Thread(() => {
      Thread.Sleep(800);
      Move(x, y); mouse_event(2, 0, 0, 0, IntPtr.Zero); Thread.Sleep(200);
      for (int i = 1; i <= 20; i++) Move(x + i * 5, y);
      keybd_event(0xA0, 0x2A, 0, IntPtr.Zero); Thread.Sleep(60); keybd_event(0xA0, 0x2A, 2, IntPtr.Zero);
      Thread.Sleep(900);
      for (int i = 1; i <= 20; i++) Move(x + 100, y - i * 5);
      Thread.Sleep(400);
      using (var shot = new Bitmap(b.Width, b.Height)) { using (var g = Graphics.FromImage(shot)) g.CopyFromScreen(0, 0, 0, 0, b.Size); shot.Save(picture); }
      mouse_event(4, 0, 0, 0, IntPtr.Zero); Thread.Sleep(1500);
      form.Invoke(new Action(form.Close));
    }) { IsBackground = true }.Start();
    Application.Run(form);
  }
}
"@
[Gesture]::Run("$try\photo.png", $picturePath)
for ($i = 0; $i -lt 40 -and -not (Test-Path "$try\photo.jpg"); $i++) { Start-Sleep -Milliseconds 250 }
Write-Host "Drop result: $([Gesture]::Result)"
Get-ChildItem $try -Name
Check (Test-Path "$try\photo.jpg") "drag, Shift, drop on JPG"
Check (Test-Path "$try\photo.png") "the original stays"

Start-Process "$app\unins000.exe" "/VERYSILENT /SUPPRESSMSGBOXES" -Wait
for ($i = 0; $i -lt 40 -and (Test-Path "$app\KumquatApp.exe"); $i++) { Start-Sleep -Milliseconds 500 }
Check (-not (Test-Path "$app\KumquatApp.exe")) "uninstalls while running"
Check ([Environment]::GetEnvironmentVariable("Path", "User") -notlike "*$app*") "cleans up PATH"
Check (Test-Path "$try\photo.jpg") "converted files stay"
