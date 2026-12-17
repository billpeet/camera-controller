function Set-PairingShortcuts {
    param([string]$InstallFolder, [switch]$Remove)
    $target = Join-Path $InstallFolder 'CameraController.Pair.exe'
    $shell = New-Object -ComObject WScript.Shell
    foreach ($location in 'CommonDesktopDirectory','CommonPrograms') {
        $path = Join-Path ([Environment]::GetFolderPath($location)) 'Camera Pairing.lnk'
        $link = $shell.CreateShortcut($path)
        if (Test-Path -LiteralPath $path) {
            if ($link.TargetPath -ne $target) {
                if ($Remove) { continue }
                throw "An unrelated shortcut already exists at $path"
            }
            if ($Remove) { Remove-Item -LiteralPath $path }
        } elseif (-not $Remove) {
            $link.TargetPath = $target
            $link.WorkingDirectory = $InstallFolder
            $link.Description = 'Pair a browser with Camera Controller'
            $link.IconLocation = "$target,0"
            $link.Save()
        }
    }
}
