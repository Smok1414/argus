# A small WinForms grid for tests/workflow-replay.mjs: "Item" and "Qty" columns, two rows.
# Every committed cell change rewrites the CSV at -Out, so the test can check what a replay entered
# without reading the screen. The CSV is also written once at start: its presence means the grid exists.
param([Parameter(Mandatory = $true)][string]$Out)

Add-Type -AssemblyName System.Windows.Forms

$form = New-Object System.Windows.Forms.Form
$form.Text = 'Argus Grid Fixture'
$form.Width = 420
$form.Height = 220
$form.StartPosition = 'CenterScreen'

$grid = New-Object System.Windows.Forms.DataGridView
$grid.Dock = 'Fill'
$grid.AllowUserToAddRows = $false
[void]$grid.Columns.Add('Item', 'Item')
[void]$grid.Columns.Add('Qty', 'Qty')
[void]$grid.Rows.Add('Apples', '1')
[void]$grid.Rows.Add('Pears', '2')

$save = {
    $lines = @('Item,Qty') + @($grid.Rows | ForEach-Object { '{0},{1}' -f $_.Cells[0].Value, $_.Cells[1].Value })
    [System.IO.File]::WriteAllLines($Out, [string[]]$lines, (New-Object System.Text.UTF8Encoding($false)))
}
$grid.add_CellValueChanged({ & $save })
$form.Controls.Add($grid)

& $save
[void]$form.ShowDialog()
