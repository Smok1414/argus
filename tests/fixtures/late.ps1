# A small WinForms window whose answers come late, for tests/late-desktop.mjs. -Busy adds a moving progress bar.
param([switch]$Busy)
Add-Type -AssemblyName System.Windows.Forms
$form = New-Object System.Windows.Forms.Form
$form.Text = 'Argus Late Fixture'; $form.Width = 460; $form.Height = 420; $form.StartPosition = 'CenterScreen'
$list = New-Object System.Windows.Forms.ListBox
$list.SetBounds(20, 110, 400, 180); $list.AccessibleName = 'Results'
$script:word = ''
$timer = New-Object System.Windows.Forms.Timer
$timer.Interval = 500
$timer.add_Tick({ $timer.Stop(); 1..4 | ForEach-Object { [void]$list.Items.Add("$script:word row $_") }; $load.Text = 'Load list'; $quiet.Enabled = $true })
$load = New-Object System.Windows.Forms.Button
$load.Text = 'Load list'; $load.SetBounds(20, 20, 120, 32)
$load.add_Click({ $list.Items.Clear(); $load.Text = 'Loading'; $script:word = 'Late'; $timer.Start() })
$quiet = New-Object System.Windows.Forms.Button
$quiet.Text = 'Check'; $quiet.SetBounds(150, 20, 120, 32)
$quiet.add_Click({ $list.Items.Clear(); $quiet.Enabled = $false; $script:word = 'Checked'; $timer.Start() })
$box = New-Object System.Windows.Forms.CheckBox
$box.Text = 'Subscribe'; $box.SetBounds(20, 66, 160, 28)
$form.Controls.AddRange(@($load, $quiet, $box, $list))
if ($Busy) {
    $bar = New-Object System.Windows.Forms.ProgressBar
    $bar.Style = 'Marquee'; $bar.MarqueeAnimationSpeed = 15; $bar.SetBounds(20, 310, 400, 40)
    $form.Controls.Add($bar)
}
[void]$form.ShowDialog()
