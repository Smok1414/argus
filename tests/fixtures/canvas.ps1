# A small WinForms window that paints its text itself, so its accessibility tree is only the frame. -Empty paints nothing.
# -Cover puts a second window over it. For tests/canvas-desktop.mjs.
param([switch]$Empty, [switch]$Cover)
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$form = New-Object System.Windows.Forms.Form
$form.Text = 'Argus Canvas Fixture'; $form.Width = 640; $form.Height = 360; $form.StartPosition = 'Manual'; $form.Location = '100,100'
$form.BackColor = 'White'
$font = New-Object System.Drawing.Font 'Segoe UI', 24
if (-not $Empty) {
    $form.add_Paint({ param($s, $e)
        $e.Graphics.DrawString('Start new game', $font, [System.Drawing.Brushes]::Black, 40, 60)
        $e.Graphics.DrawString('Leave the table', $font, [System.Drawing.Brushes]::Black, 40, 160) })
}
if ($Cover) {
    $form.add_Shown({
        $script:top = New-Object System.Windows.Forms.Form
        $top.Text = 'Argus Cover'; $top.Width = 640; $top.Height = 360; $top.StartPosition = 'Manual'; $top.Location = '110,110'
        $top.Show() })
}
[void]$form.ShowDialog()
