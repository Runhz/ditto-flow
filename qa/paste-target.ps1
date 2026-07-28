param(
    [switch]$Maximized
)

$ErrorActionPreference = 'Stop'
chcp 65001 > $null
[Console]::InputEncoding = [System.Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

$form = [System.Windows.Forms.Form]::new()
$form.Text = 'Ditto Flow Paste Target'
$form.StartPosition = [System.Windows.Forms.FormStartPosition]::CenterScreen
$form.Size = [System.Drawing.Size]::new(680, 420)
$form.TopMost = $false
if ($Maximized) {
    $form.WindowState = [System.Windows.Forms.FormWindowState]::Maximized
}

$textBox = [System.Windows.Forms.TextBox]::new()
$textBox.Name = 'PasteTarget'
$textBox.Multiline = $true
$textBox.Dock = [System.Windows.Forms.DockStyle]::Fill
$textBox.Font = [System.Drawing.Font]::new('Microsoft YaHei UI', 14)
$textBox.BorderStyle = [System.Windows.Forms.BorderStyle]::FixedSingle
$form.Controls.Add($textBox)

$form.Add_Shown({
    $form.Activate()
    $textBox.Focus()
})

[System.Windows.Forms.Application]::Run($form)
