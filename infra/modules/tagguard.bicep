// Tag guard: Automation account + runbook that re-applies the lab tags (CostControl=Ignore, ...) every 5 min.
// The 5-minute cadence is created by scripts/setup-tag-guard.ps1 (Automation schedules are at most hourly, so it
// links 12 hourly schedules offset by 5 minutes; schedules/job links are immutable, so they are not in Bicep).
param location string
param tags object
param name string
param runbookUrl string

// Tag Contributor (built-in)
var tagContributorRoleId = '4a9ae827-6dc8-4573-8ac7-8239d42aa03f'

resource aa 'Microsoft.Automation/automationAccounts@2023-11-01' = {
  name: name
  location: location
  tags: tags
  identity: { type: 'SystemAssigned' }
  properties: {
    sku: { name: 'Basic' }
    publicNetworkAccess: true
    disableLocalAuth: true
  }
}

resource runbook 'Microsoft.Automation/automationAccounts/runbooks@2023-11-01' = {
  parent: aa
  name: 'Set-ReproTags'
  location: location
  tags: tags
  properties: {
    runbookType: 'PowerShell72'
    logProgress: false
    logVerbose: false
    description: 'Re-applies the lab tags to the resource group and all resources in it.'
    publishContentLink: { uri: runbookUrl }
  }
}

resource ra 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(resourceGroup().id, aa.id, tagContributorRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', tagContributorRoleId)
    principalId: aa.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

output name string = aa.name
