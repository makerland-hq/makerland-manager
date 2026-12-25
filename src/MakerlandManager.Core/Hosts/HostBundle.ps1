# Sent ahead of every call and run in the call's own scope, so nothing outlives the call. Each public function returns
# one JSON string. CIM rather than the Hyper-V and FailoverClusters modules: they take a second or more to load.

function Get-MmHostFacts {
    $ns = 'root\virtualization\v2'
    $os = Get-CimInstance Win32_OperatingSystem -Property CSName, FreePhysicalMemory, TotalVisibleMemorySize
    $vmms = Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemManagementServiceSettingData -Property DefaultExternalDataRoot
    $refresher = Get-Item "$env:ProgramFiles\Proof\proof-refresher.exe" -ErrorAction SilentlyContinue

    $cluster = $null
    if ((Get-Service ClusSvc -ErrorAction SilentlyContinue).Status -eq 'Running') {
        $mc = 'root\MSCluster'
        $cluster = @{
            name  = (Get-CimInstance -Namespace $mc -ClassName MSCluster_Cluster -Property Name).Name
            nodes = @(Get-CimInstance -Namespace $mc -ClassName MSCluster_Node -Property Name, State | ForEach-Object { @{ name = $_.Name; state = [int]$_.State } })
            vms   = @(Get-CimInstance -Namespace $mc -ClassName MSCluster_Resource -Filter "Type = 'Virtual Machine'" -Property PrivateProperties | ForEach-Object { $_.PrivateProperties.VmID })
            csvs  = @(Get-ChildItem "$env:SystemDrive\ClusterStorage" -Directory -ErrorAction SilentlyContinue | ForEach-Object FullName)
        }
    }

    @{
        name        = $os.CSName
        freeMemory  = [long]$os.FreePhysicalMemory * 1KB
        totalMemory = [long]$os.TotalVisibleMemorySize * 1KB
        vmHome      = $vmms.DefaultExternalDataRoot
        refresher   = $(if ($refresher) { $refresher.VersionInfo.ProductVersion })
        switches    = @(Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualEthernetSwitch -Property ElementName | ForEach-Object ElementName)
        cluster     = $cluster
    }
}

function Get-MmVms {
    $ns = 'root\virtualization\v2'

    # Settings of every kind are keyed 'Microsoft:<VM id>\...'. A checkpoint's have its own id, so they drop out.
    function ByVm($items) {
        $map = @{}
        foreach ($item in $items) {
            if ($item.InstanceID -match '^Microsoft:([0-9A-Fa-f-]{36})') {
                $id = $Matches[1].ToUpperInvariant()
                if (-not $map[$id]) { $map[$id] = [Collections.ArrayList]@() }
                [void]$map[$id].Add($item)
            }
        }
        $map
    }

    $settings = @{}
    foreach ($s in Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualSystemSettingData -Filter "VirtualSystemType = 'Microsoft:Hyper-V:System:Realized'" -Property VirtualSystemIdentifier, Notes, VirtualSystemSubType, SecureBootEnabled) {
        $settings[$s.VirtualSystemIdentifier.ToUpperInvariant()] = $s
    }
    $cpus = ByVm (Get-CimInstance -Namespace $ns -ClassName Msvm_ProcessorSettingData -Property InstanceID, VirtualQuantity)
    $memory = ByVm (Get-CimInstance -Namespace $ns -ClassName Msvm_MemorySettingData -Property InstanceID, VirtualQuantity)
    $disks = ByVm (Get-CimInstance -Namespace $ns -ClassName Msvm_StorageAllocationSettingData -Filter 'ResourceType = 31' -Property InstanceID, HostResource)
    $connections = ByVm (Get-CimInstance -Namespace $ns -ClassName Msvm_EthernetPortAllocationSettingData -Property InstanceID, HostResource)
    $vlans = ByVm (Get-CimInstance -Namespace $ns -ClassName Msvm_EthernetSwitchPortVlanSettingData -Property InstanceID, AccessVlanId, OperationMode)
    $ips = @{}
    foreach ($g in Get-CimInstance -Namespace $ns -ClassName Msvm_GuestNetworkAdapterConfiguration -Property InstanceID, IPAddresses) {
        if ($g.InstanceID -match '^Microsoft:GuestNetwork\\([0-9A-Fa-f-]{36})\\') {
            $id = $Matches[1].ToUpperInvariant()
            if (-not $ips[$id]) { $ips[$id] = [Collections.ArrayList]@() }
            [void]$ips[$id].AddRange(@($g.IPAddresses | Where-Object { $_ }))
        }
    }
    $switches = @{}
    foreach ($s in Get-CimInstance -Namespace $ns -ClassName Msvm_VirtualEthernetSwitch -Property Name, ElementName) {
        $switches[$s.Name.ToUpperInvariant()] = $s.ElementName
    }

    foreach ($vm in Get-CimInstance -Namespace $ns -ClassName Msvm_ComputerSystem -Filter "Caption = 'Virtual Machine'" -Property Name, ElementName, EnabledState) {
        $id = $vm.Name.ToUpperInvariant()
        $s = $settings[$id]
        $connection = @($connections[$id])[0]
        $vlan = @($vlans[$id])[0]
        $mem = @($memory[$id])[0]
        @{
            id         = $id
            name       = $vm.ElementName
            state      = [int]$vm.EnabledState
            generation = $(if ($s.VirtualSystemSubType -match '(\d)$') { [int]$Matches[1] })
            secureBoot = [bool]$s.SecureBootEnabled
            cpus       = [int](@($cpus[$id])[0].VirtualQuantity)
            memoryMb   = [long]$mem.VirtualQuantity
            disks      = @(@($disks[$id]) | Where-Object { $_ } | ForEach-Object { @($_.HostResource)[0] })
            'switch'   = $(if ($connection -and "$($connection.HostResource)" -match ',Name="([^"]+)"') { $switches[$Matches[1].ToUpperInvariant()] })
            vlan       = $(if ($vlan -and $vlan.OperationMode -eq 1) { [int]$vlan.AccessVlanId })
            ips        = @(@($ips[$id]) | Where-Object { $_ })
            notes      = (@($s.Notes) -join "`n")
        }
    }
}

function Get-MmFileSystems([string[]] $Paths) {
    # Win32_Volume calls every cluster volume CSVFS. Only MSFT_Volume's number tells what is under it.
    $names = @{ 14 = 'NTFS'; 15 = 'ReFS'; 32768 = 'NTFS'; 32769 = 'ReFS' }
    $volumes = @{}
    foreach ($v in Get-CimInstance -Namespace root\Microsoft\Windows\Storage -ClassName MSFT_Volume -ErrorAction SilentlyContinue) {
        $name = $names[[int]$v.CimInstanceProperties['FileSystemType'].Value]
        if ($v.Path -match '\{[0-9A-Fa-f-]{36}\}') { $volumes[$Matches[0]] = $name }
        if ([int]$v.DriveLetter) { $volumes["$($v.DriveLetter):"] = $name }
    }

    $found = @{}
    foreach ($path in $Paths) {
        $target = "$((Get-Item -LiteralPath $path -ErrorAction SilentlyContinue).Target)"
        $volume = if ($target -match 'Volume(\{[0-9A-Fa-f-]{36}\})') { $Matches[1] } elseif ($path -match '^[A-Za-z]:') { $Matches[0] }
        if ($volume -and $volumes[$volume]) { $found[$path] = $volumes[$volume] }
    }
    $found
}

function Get-MmHost {
    $facts = Get-MmHostFacts
    $facts.fileSystems = Get-MmFileSystems @(@($facts.vmHome) + @($facts.cluster.csvs) | Where-Object { $_ })
    ConvertTo-Json -Depth 5 -Compress $facts
}

function Get-MmInventory {
    ConvertTo-Json -Depth 6 -Compress @{ host = Get-MmHostFacts; vms = @(Get-MmVms) }
}

function Get-MmImages([string] $Path) {
    $root = (Get-Item -LiteralPath $Path -ErrorAction Stop).FullName.TrimEnd('\') + '\'
    $images = foreach ($file in Get-ChildItem -LiteralPath $Path -Filter *.vhdx -File -Recurse -Depth 3 -ErrorAction Stop) {
        $sidecar = [IO.Path]::ChangeExtension($file.FullName, '.json')
        @{
            name     = $file.FullName.Substring($root.Length)
            size     = $file.Length
            modified = $file.LastWriteTimeUtc.ToString('o')
            build    = $(if (Test-Path -LiteralPath $sidecar) { Get-Content -LiteralPath $sidecar -Raw })
            buildPath = $sidecar
        }
    }
    ConvertTo-Json -Depth 3 -Compress @{ images = @($images) }
}
