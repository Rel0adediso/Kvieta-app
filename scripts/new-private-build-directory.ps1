function New-PrivateBuildDirectory([string]$BuildRoot) {
    $parent = [IO.Path]::GetFullPath($BuildRoot)
    $parentDirectory = [IO.Directory]::CreateDirectory($parent)
    for ($directory = $parentDirectory; $null -ne $directory; $directory = $directory.Parent) {
        if ($directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw "A build directory cannot traverse a reparse point: $($directory.FullName)"
        }
    }

    $current = [Security.Principal.WindowsIdentity]::GetCurrent()
    try {
        $trustedSids = @($current.User.Value, 'S-1-5-18', 'S-1-5-32-544') | Select-Object -Unique
        $parentAcl = Get-Acl -LiteralPath $parent
        if ($parentAcl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin $trustedSids) {
            throw "The build root is owned by a different user: $parent"
        }
        $replaceRights = [Security.AccessControl.FileSystemRights]'DeleteSubdirectoriesAndFiles, ChangePermissions, TakeOwnership'
        foreach ($rule in $parentAcl.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier])) {
            if ($rule.AccessControlType -eq 'Allow' -and ($rule.PropagationFlags -band 'InheritOnly') -eq 0 -and
                ($rule.FileSystemRights -band $replaceRights) -ne 0 -and $rule.IdentityReference.Value -notin $trustedSids) {
                throw "Another user can replace files in the build root: $parent"
            }
        }

        $acl = [Security.AccessControl.DirectorySecurity]::new()
        $acl.SetAccessRuleProtection($true, $false)
        foreach ($sid in $trustedSids) {
            $rule = [Security.AccessControl.FileSystemAccessRule]::new(
                [Security.Principal.SecurityIdentifier]::new($sid), 'FullControl',
                'ContainerInherit, ObjectInherit', 'None', 'Allow')
            $acl.AddAccessRule($rule)
        }
        $privatePath = Join-Path $parent "KvietaBuild-$([guid]::NewGuid().ToString('N'))"
        $directory = [IO.DirectoryInfo]::new($privatePath)
        if ($PSVersionTable.PSEdition -eq 'Desktop') { $directory.Create($acl) }
        else { [IO.FileSystemAclExtensions]::Create($directory, $acl) }
        return $privatePath
    }
    finally {
        $current.Dispose()
    }
}

function Remove-PrivateBuildDirectory([string]$BuildRoot, [string]$Path) {
    try {
        $directory = Get-Item -LiteralPath $Path -ErrorAction SilentlyContinue
        $parent = [IO.Path]::GetFullPath($BuildRoot).TrimEnd('\', '/')
        if ($null -ne $directory -and $directory.Parent.FullName.TrimEnd('\', '/') -eq $parent -and
            $directory.Name -match '^KvietaBuild-[a-f0-9]{32}$' -and
            -not $directory.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            Remove-Item -LiteralPath $directory.FullName -Recurse -Force
        }
    }
    catch {
        Write-Warning "Could not remove the private build directory: $Path"
    }
}
