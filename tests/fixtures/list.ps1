# A small WinForms window with a long list, a virtual list view and a short list, for tests/list-desktop.mjs.
Add-Type -AssemblyName System.Windows.Forms
$form = New-Object System.Windows.Forms.Form
$form.Text = 'Argus List Fixture'; $form.Width = 660; $form.Height = 320; $form.StartPosition = 'CenterScreen'
$long = New-Object System.Windows.Forms.ListBox
$long.SetBounds(20, 20, 180, 180); $long.AccessibleName = 'Long list'
1..300 | ForEach-Object { [void]$long.Items.Add("Long row $_") }
$virtual = New-Object System.Windows.Forms.ListView
$virtual.SetBounds(220, 20, 220, 180); $virtual.AccessibleName = 'Virtual list'; $virtual.View = 'Details'
[void]$virtual.Columns.Add('Row', 180)
$virtual.VirtualMode = $true
$virtual.add_RetrieveVirtualItem({ param($s, $e) $e.Item = New-Object System.Windows.Forms.ListViewItem("Virtual row $($e.ItemIndex + 1)") })
$virtual.VirtualListSize = 1000
$short = New-Object System.Windows.Forms.ListBox
$short.SetBounds(460, 20, 160, 180); $short.AccessibleName = 'Short list'
1..3 | ForEach-Object { [void]$short.Items.Add("Short row $_") }
$form.Controls.AddRange(@($long, $virtual, $short))
$form.add_Shown({ $long.TopIndex = 150 })
[void]$form.ShowDialog()
