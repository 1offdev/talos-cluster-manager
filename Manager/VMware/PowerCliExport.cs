using System.Text.Json;

namespace Manager;

internal static class PowerCliExport
{
    internal static string Render(string json)
    {
        using var plan = JsonDocument.Parse(json);
        var cleanup = plan.RootElement.GetProperty("cleanup").ValueKind == JsonValueKind.Array;
        // Re-encode data as JSON inside a literal here-string. Inventory names never become PowerShell syntax.
        var data = JsonSerializer.Serialize(plan.RootElement, new JsonSerializerOptions { WriteIndented = true });
        return Header + "\n" + data + "\n" + Common + "\n" + (cleanup ? Cleanup : Setup) + "\n" + Run + "\n";
    }

    private const string Header = """
#requires -Version 7.4
#requires -Modules VMware.VimAutomation.Core
# Independent vCenter inventory script. Review the data and operations before running.
# Start a fresh pwsh -NoProfile session with the vCenter CA trusted. Run without
# arguments for read-only inspection. -Apply requires typed confirmation.
# Use an administrator with full inventory and permissions visibility. Do not run
# concurrent infrastructure operations. A failure stops here, without rollback.
# Manage local SSO users separately in vSphere Client > Administration > Single Sign On.
param([switch]$Apply)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# The reviewed plan is data only. IDs, parent paths and role definitions are checked live.
$plan = @'
""";

    private const string Common = """
'@ | ConvertFrom-Json
$layout = $plan.layout
$spec = $layout.request.template
$parent = $layout.request.parent
$uuid, $dcId = $parent.datacenter.Split('/')
$upn = $layout.principal
$account = $layout.request.account
$domain = $layout.domain
$login = "$domain\$account"
$endpoint = [uri]$plan.endpoint
if ($endpoint.Scheme -ne 'https' -or $endpoint.UserInfo -or $endpoint.PathAndQuery -ne '/' -or
    $endpoint.Fragment -or $upn -cne "$account@$domain" -or $account -cnotmatch '^svc-[a-z0-9][a-z0-9_-]{1,43}$') {
    throw 'Invalid endpoint or service identity. Export the plan again.'
}

function Get-ObjectId($reference) {
    if (!$reference.Type -or !$reference.Value) { throw 'Missing inventory reference.' }
    "$($reference.Type):$($reference.Value)"
}

# Use managed object references for selection. Display paths never select an object.
function Get-Entity($key, [string[]]$fields = @('Name','Parent')) {
    if ($key -cnotmatch '^[A-Za-z0-9]+:[A-Za-z0-9_-]+$') { throw "Invalid reference $key" }
    $entity = Get-View -Server $server -Id $key.Replace(':','-') -Property $fields
    if (!$entity -or (Get-ObjectId $entity.MoRef) -cne $key) { throw "Cannot verify $key" }
    $entity
}

function Assert-Path($key, $expected) {
    $path = ''
    for ($i = 0; $key -cne $inventoryRoot; $i++) {
        if ($i -gt 128) { throw 'Cannot resolve inventory path.' }
        $node = Get-Entity $key
        $path = '/' + $node.Name + $path
        $key = Get-ObjectId $node.Parent
    }
    if ($path -cne $expected) { throw "Path changed. Expected $expected but found $path" }
}

function Assert-Placement {
    $dc = Get-Entity $dcId
    $compute = Get-Entity $parent.compute Name,Host,Network,Datastore,ResourcePool
    $store = Get-Entity $parent.datastore
    $network = Get-Entity $parent.network
    $pool = Get-Entity $parent.pool Name,Owner
    if ($dc.Name -cne $layout.labels[0] -or $compute.Name -cne $layout.labels[1] -or
        $pool.Name -cne $layout.labels[3] -or $store.Name -cne $layout.labels[4] -or $network.Name -cne $layout.labels[5] -or
        (Get-ObjectId $pool.Owner) -cne $parent.compute -or $store.MoRef.Value -cnotin $compute.Datastore.Value -or
        $network.MoRef.Value -cnotin $compute.Network.Value) { throw 'Placement changed. Review inventory again.' }
    Assert-Path $parent.folder $layout.labels[2]
    Assert-Path $parent.pool $plan.poolPath
    if (!$spec.createPools -and (Get-ObjectId $compute.ResourcePool) -ceq $parent.pool) {
        throw 'The compute root pool cannot receive direct grants. Select a child pool.'
    }
    $expectedBrowse = @($dcId,$parent.compute)
    if ($parent.compute.StartsWith('ClusterComputeResource:')) {
        foreach ($member in $compute.Host) { $expectedBrowse += Get-ObjectId $member }
    }
    if ((Get-ObjectId (Get-Entity $dcId VmFolder).VmFolder) -cne $parent.folder) { $expectedBrowse += $parent.folder }
    if ($spec.createPools -and (Get-ObjectId $compute.ResourcePool) -cne $parent.pool) { $expectedBrowse += $parent.pool }
    if ($parent.network.StartsWith('DistributedVirtualPortgroup:')) {
        $expectedBrowse += Get-ObjectId (Get-Entity $parent.network Config).Config.DistributedVirtualSwitch
    }
    if (Compare-Object -CaseSensitive $expectedBrowse $layout.browse) { throw 'Host, switch or parent selection changed.' }
    foreach ($key in $layout.browse) {
        $null = Get-Entity $key
        if ($key.StartsWith('HostSystem:') -and ($parent.compute.StartsWith('ComputeResource:') -or
            (Get-ObjectId (Get-Entity $key).Parent) -cne $parent.compute)) { throw "Host grant conflict on $key" }
    }
}

function Assert-Identity {
    $directory = Get-View -Server $server -Id $content.UserDirectory
    $user = $directory.RetrieveUserGroups($domain, $account, $null, $null, $true, $true, $false)
    if (!$user -or $user.Length -ne 1 -or $user[0].Group -or $user[0].Principal -notin @($login,$upn,$account)) {
        throw "Verify the dedicated local SSO account $upn in vSphere Client before continuing."
    }
    foreach ($group in $directory.RetrieveUserGroups($domain, '', $null, $login, $false, $false, $true)) {
        if (!$group.Group -or $group.Principal -notin @('Users','Everyone',"$domain\Users","$domain\Everyone")) {
            throw "Unexpected group membership for $upn. Review this account in vSphere."
        }
    }
}

# vCenter automatically adds the three System privileges to custom roles.
function Get-RoleId($name) {
    $auth.UpdateViewData('RoleList')
    $found = @($auth.RoleList | Where-Object { $_.Name -eq $name })
    if ($found.Count -eq 0) { return }
    if ($found.Count -ne 1 -or $found[0].Name -cne $name) { throw "Role name conflict for $name" }
    $role = $found[0]
    if ($name -eq 'ReadOnly') {
        if ($role.RoleId -ne -2) { throw 'ReadOnly must be the built-in role.' }
    } else {
        $actual = @($role.Privilege | Where-Object { $_ -cnotin @('System.Read','System.View','System.Anonymous') })
        if ($role.System -or (Compare-Object -CaseSensitive $plan.roles.$name $actual)) { throw "Different role definition for $name" }
    }
    $role.RoleId
}

function Test-Principal($permission) {
    !$permission.Group -and $permission.Principal -in @($upn, $login)
}

function Get-DirectGrant($entity) {
    $auth.RetrieveEntityPermissions($entity.MoRef, $false) | Where-Object { $_ -and (Test-Principal $_) }
}
""";

    private const string Setup = """
$reviewedGrants = @{}
$reviewedChildren = @{}
$reviewedRoles = @{}
$operation = 'SETUP'
Write-Host "First create or verify $upn in the local SSO domain with no additional groups."
Write-Host 'Inspect any matching existing resources and verify their ownership before applying.'

function New-Allocation {
    # Match vSphere defaults. No reservation, expandable, unlimited, normal shares.
    $allocation = [VMware.Vim.ResourceAllocationInfo]::new()
    $allocation.Reservation = 0
    $allocation.ExpandableReservation = $true
    $allocation.Limit = -1
    $allocation.Shares = [VMware.Vim.SharesInfo]::new()
    $allocation.Shares.Level = 'normal'
    $allocation
}

# Match an exact child of one parent only. Empty containers may be reused on a rerun.
function Resolve-Child($parentKey, $name, $expected, $kind, $change, [switch]$RootFolder) {
    $pool = $kind -eq 'ResourcePool'
    $field = if ($pool) { 'ResourcePool' } else { 'ChildEntity' }
    $object = $null
    if ($parentKey) {
        $container = Get-Entity $parentKey $field
        foreach ($ref in $container.$field) {
            $child = Get-Entity (Get-ObjectId $ref) Name
            if ($child.Name -ne $name) { continue }
            if ($object -or $child.Name -cne $name -or $ref.Type -cne $kind) { throw "Conflicting child $name" }
            $object = Get-ObjectId $ref
        }
    }
    if ($expected -and $object -cne $expected) { throw "Missing or replaced $expected" }
    $slot = "$kind/$RootFolder/$name"
    if ($change -and $reviewedChildren[$slot] -cne $object) { throw "Child changed since preview. Review $name again." }
    $reviewedChildren[$slot] = $object
    if (!$object) {
        $location = if ($parentKey) { $parentKey } else { $spec.folder }
        Write-Host "Create $kind $name under $location"
        if (!$change) { return }
        if (!$parentKey) { throw 'Missing parent.' }
        if ($pool) {
            $config = [VMware.Vim.ResourceConfigSpec]::new()
            $config.CpuAllocation = New-Allocation
            $config.MemoryAllocation = New-Allocation
            $object = Get-ObjectId $container.CreateResourcePool($name, $config)
        } else {
            $object = Get-ObjectId $container.CreateFolder($name)
        }
    } else {
        Write-Host "Reuse $kind $name ($object)"
    }
    $fields = @('Name','Parent',$field)
    if ($pool) { $fields += 'Vm','Owner' }
    $item = Get-Entity $object $fields
    if ($item.Name -cne $name -or (Get-ObjectId $item.Parent) -cne $parentKey -or
        ($pool -and ($item.Vm -or (Get-ObjectId $item.Owner) -cne $parent.compute))) { throw "Conflict on $object" }
    foreach ($member in $item.$field) {
        if (!$RootFolder -or $member.Type -cne 'Folder' -or (Get-Entity (Get-ObjectId $member) Name).Name -cnotin $spec.environments) {
            throw "Unexpected contents in $object"
        }
    }
    $object
}

function Grant-Access($key, $name, $propagate, $change, $label = '') {
    $roleId = Get-RoleId $name
    if ($change -and $name -ne 'ReadOnly' -and $reviewedRoles[$name] -ne $roleId) { throw "Role changed for $name" }
    if ($key) {
        $entity = Get-Entity $key
        $existing = Get-DirectGrant $entity
        if ($change -and $reviewedGrants.ContainsKey($key) -ne [bool]$existing) { throw "Access changed on $key" }
        if ($existing) {
            if ($existing.RoleId -ne $roleId -or $existing.Propagate -ne $propagate) { throw "Permission conflict on $key" }
            $reviewedGrants[$key] = $roleId
            Write-Host "Keep $name on $key"
            return
        }
    }
    $targetLabel = if ($key) { $key } else { "the new $label" }
    Write-Host "Grant $name on $targetLabel (propagate=$propagate)"
    if (!$change) { return }
    if (!$key -or $null -eq $roleId) { throw "Missing target or role for $name" }
    if ($propagate -and (Get-Entity $key ChildEntity).ChildEntity) { throw "Folder $key is occupied." }
    $grant = [VMware.Vim.Permission]::new()
    $grant.Entity = $entity.MoRef
    $grant.Principal = $login
    $grant.RoleId = $roleId
    $grant.Propagate = $propagate
    $auth.SetEntityPermissions($entity.MoRef, @($grant))
    $saved = Get-DirectGrant $entity
    if (!$saved -or $saved.RoleId -ne $roleId -or $saved.Propagate -ne $propagate) { throw "Verify permission on $key" }
}

function Assert-Scope {
    foreach ($grant in $auth.RetrieveAllPermissions()) {
        if (!(Test-Principal $grant)) { continue }
        $key = Get-ObjectId $grant.Entity
        if ($reviewedGrants[$key] -ne $grant.RoleId) { throw "Access outside the reviewed plan on $key" }
    }
}

function Invoke-Plan($change) {
    Assert-Placement
    Assert-Identity
    if ($change) { Assert-Scope }
    if ($spec.createPools -and $parent.compute.StartsWith('ClusterComputeResource:') -and
        !(Get-Entity $parent.compute ConfigurationEx).ConfigurationEx.DrsConfig.Enabled) { throw 'Child pools require DRS.' }
    if ((Get-RoleId ReadOnly) -ne -2) { throw 'Missing built-in ReadOnly role.' }
    foreach ($entry in $plan.roles.PSObject.Properties) {
        $name = $entry.Name
        $id = Get-RoleId $name
        if ($change -and $reviewedRoles[$name] -ne $id) { throw "Role changed since preview. Review $name again." }
        $reviewedRoles[$name] = $id
        if ($null -eq $id) {
            if (!$plan.readOnlyReview -and $name -cnotin $layout.newRoles) { throw "Missing reviewed role $name" }
            Write-Host "Create $name with $($entry.Value -join ', ')"
            if ($change) {
                $null = $auth.AddAuthorizationRole($name, $entry.Value)
                $reviewedRoles[$name] = Get-RoleId $name
                if ($null -eq $reviewedRoles[$name]) { throw "Check role $name" }
            }
        } else { Write-Host "Reuse $name" }
    }

    $root = Resolve-Child $parent.folder $spec.folder $layout.root Folder $change -RootFolder
    foreach ($key in $layout.browse) { Grant-Access $key ReadOnly $false $change }
    Grant-Access $root ReadOnly $false $change $spec.folder
    Grant-Access $parent.datastore TCM-Storage $false $change
    Grant-Access $parent.network TCM-Network $false $change
    if (!$spec.createPools) { Grant-Access $parent.pool TCM-Compute $false $change }
    foreach ($target in $layout.targets) {
        if ($spec.createPools) {
            $name = "$($spec.poolPrefix)-$($target.name)"
            $pool = Resolve-Child $parent.pool $name $target.pool ResourcePool $change
            Grant-Access $pool TCM-Compute $false $change $name
        }
        $folder = Resolve-Child $root $target.name $target.folder Folder $change
        Grant-Access $folder TCM-VMs $true $change $target.name
    }
    if (!$change) { Assert-Scope }
    if ($change) { Write-Host "Direct permissions verified. Check effective access separately as $upn." }
}
""";

    private const string Cleanup = """
$operation = 'REMOVE'
$selected = @($plan.cleanup | Where-Object { $null -eq $_.keep })
$revocations = @($selected | Where-Object { $_.kind -eq 'Permission' })
Write-Warning 'Stop deployments and disconnect the service account from management tools first. Keep this inventory idle.'
foreach ($item in $plan.cleanup) {
    if ($null -ne $item.keep) { Write-Host "Retain $($item.kind) $($item.id) ($($item.keep))" }
}

function Revoke-Access($item, $change) {
    if ($item.inventoryPath) { Assert-Path $item.id $item.inventoryPath }
    $entity = Get-Entity $item.id
    $grant = Get-DirectGrant $entity
    if (!$grant -or $grant.Principal -ne $item.principal -or $grant.RoleId -ne $item.roleId -or
        $grant.Propagate -ne ($item.name -eq 'TCM-VMs') -or (Get-RoleId $item.name) -ne $item.roleId) {
        throw "Direct assignment changed on $($item.id). Review again."
    }
    if ($change) {
        $auth.RemoveEntityPermission($entity.MoRef, $grant.Principal, $false)
        if (Get-DirectGrant $entity) { throw "Permission remains on $($item.id)" }
    }
}

function Remove-EmptyContainer($item, $change) {
    $pool = $item.kind -eq 'Pool'
    $fields = if ($pool) { 'Name','Parent','ResourcePool','Vm' } else { 'Name','Parent','ChildEntity' }
    $childField = if ($pool) { 'ResourcePool' } else { 'ChildEntity' }
    $kind = if ($pool) { 'ResourcePool' } else { 'Folder' }
    Assert-Path $item.id $item.inventoryPath
    $node = Get-Entity $item.id $fields
    if ($node.MoRef.Type -cne $kind -or (Get-ObjectId $node.Parent) -cne $item.parent -or
        $node.Name -cne $item.name -or ($pool -and $node.Vm)) { throw "Unsafe container $($item.id)" }
    foreach ($permission in $auth.RetrieveEntityPermissions($node.MoRef, $false)) {
        if ($change -or !(Test-Principal $permission) -or !($revocations | Where-Object { $_.id -ceq $item.id })) {
            throw "Direct assignments remain on $($item.id)"
        }
    }
    foreach ($child in $node.$childField) {
        $childId = Get-ObjectId $child
        if ($change -or !($selected | Where-Object { $_.parent -ceq $item.id -and $_.id -ceq $childId })) {
            throw "Unexpected child $childId in $($item.id)"
        }
    }
    if (!$change) { return }
    # vSphere can recursively destroy contents. Recheck immediately and never retry a task.
    $node.UpdateViewData()
    if ($node.$childField -or ($pool -and $node.Vm) -or $node.Name -cne $item.name -or
        (Get-ObjectId $node.Parent) -cne $item.parent) { throw 'Container changed before removal.' }
    $task = $node.Destroy_Task()
    $deadline = [DateTime]::UtcNow.AddMinutes(2)
    do {
        $state = (Get-View -Server $server -Id $task -Property Info.State).Info.State
        if ($state -eq 'success') { break }
        if ($state -eq 'error' -or [DateTime]::UtcNow -ge $deadline) { throw "Check vCenter task $task before retrying." }
        Start-Sleep -Seconds 1
    } while ($true)
    foreach ($child in (Get-Entity $item.parent $childField).$childField) {
        if ((Get-ObjectId $child) -ceq $item.id) { throw "Removal unconfirmed for $($item.id)" }
    }
}

function Invoke-Plan($change) {
    Assert-Placement
    if ($layout.request.resume) { Assert-Identity }
    $all = $auth.RetrieveAllPermissions()
    foreach ($grant in $all) {
        if (!(Test-Principal $grant)) { continue }
        $key = Get-ObjectId $grant.Entity
        if (!($plan.cleanup | Where-Object { $_.kind -eq 'Permission' -and $_.id -ceq $key -and $_.roleId -eq $grant.RoleId })) {
            throw "Unexpected access for $upn on $key"
        }
    }
    if ($change -and ($selected | Where-Object { $_.origin -like 'Unverified*' })) {
        if ((Read-Host "Confirm ownership of unverified resources by typing OWN $upn") -cne "OWN $upn") { throw 'Cancelled.' }
    }
    foreach ($item in $selected) {
        if ($item.kind -ne 'Account') {
            Write-Host "Remove $($item.kind) $($item.name) $($item.id) $($item.inventoryPath) ($($item.origin))"
        }
        switch ($item.kind) {
            Permission { Revoke-Access $item $change }
            Folder { Remove-EmptyContainer $item $change }
            Pool { Remove-EmptyContainer $item $change }
            Role {
                if ($item.name -cnotin $plan.roles.PSObject.Properties.Name -or (Get-RoleId $item.name) -ne $item.roleId) {
                    throw "Role changed for $($item.name)"
                }
                foreach ($grant in $auth.RetrieveRolePermissions($item.roleId)) {
                    $key = Get-ObjectId $grant.Entity
                    if ($change -or !(Test-Principal $grant) -or !($revocations | Where-Object { $_.id -ceq $key })) {
                        throw "Role $($item.name) is still assigned."
                    }
                }
                if ($change) {
                    $auth.RemoveAuthorizationRole($item.roleId, $true)
                    if ($null -ne (Get-RoleId $item.name)) { throw 'Role removal unconfirmed.' }
                }
            }
            Account {
                if ($change -and ($auth.RetrieveAllPermissions() | Where-Object { $_ -and (Test-Principal $_) })) {
                    throw "Permissions remain for $upn"
                }
                Write-Warning "Manual step after cleanup. Verify ownership and delete $upn in vSphere Client if still appropriate."
            }
            default { throw 'Unknown cleanup action.' }
        }
    }
    if ($change) { Write-Host 'Inventory cleanup finished. Check manual SSO steps and remove any saved connection separately.' }
}
""";

    private const string Run = """
# Authenticate only to the reviewed origin. Never store the administrator password.
Set-PowerCLIConfiguration -Scope Session -InvalidCertificateAction Fail -Confirm:$false | Out-Null
Write-Host "vCenter $endpoint ($uuid)    Service account $upn"
Write-Host "Parent folder $($layout.labels[2])    Parent pool $($plan.poolPath)"
$credential = Get-Credential -Message "Temporary vCenter administrator for $endpoint"
if (!$credential -or $credential.UserName -in @($upn,$login,$account)) { throw 'Use a separate administrator account.' }
$server = Connect-VIServer -Server $endpoint.Host -Port $endpoint.Port -Protocol https -Credential $credential -NotDefault
try {
    $content = (Get-View -Id ServiceInstance -Server $server).Content
    if (!$uuid -or $content.About.InstanceUuid -cne $uuid) { throw 'Wrong vCenter instance.' }
    $inventoryRoot = Get-ObjectId $content.RootFolder
    $auth = Get-View -Server $server -Id $content.AuthorizationManager -Property RoleList
    Invoke-Plan $false
    if (!$Apply) { Write-Host 'Dry run complete. No changes made.'; return }
    $confirmation = "$operation $upn"
    if ((Read-Host "Type $confirmation to proceed") -cne $confirmation) { throw 'Cancelled.' }
    Invoke-Plan $true
} finally {
    Disconnect-VIServer -Server $server -Confirm:$false
}
""";
}
