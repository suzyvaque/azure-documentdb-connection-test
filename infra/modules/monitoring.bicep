// Log Analytics workspace, custom tables and Data Collection Rules (bodies in monitoring/dcr/*.json).
param location string
param tags object
param workspaceName string = 'law-repro'
param retentionDays int = 30

var dcrEvents = loadJsonContent('../../monitoring/dcr/events-json.json')
var dcrHuman = loadJsonContent('../../monitoring/dcr/human-text.json')
var dcrPerf = loadJsonContent('../../monitoring/dcr/perf.json')

resource law 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: workspaceName
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: retentionDays
  }
}

var eventsColumns = filter(dcrEvents.streamDeclarations['Custom-ReproEventsJson'].columns, c => c.name != 'TimeGenerated')

resource tblEvents 'Microsoft.OperationalInsights/workspaces/tables@2023-09-01' = {
  parent: law
  name: 'ReproEvents_CL'
  properties: {
    schema: {
      name: 'ReproEvents_CL'
      columns: concat([ { name: 'TimeGenerated', type: 'dateTime' } ], map(eventsColumns, c => {
        name: c.name
        type: c.type == 'datetime' ? 'dateTime' : c.type
      }))
    }
  }
}

resource tblHuman 'Microsoft.OperationalInsights/workspaces/tables@2023-09-01' = {
  parent: law
  name: 'ReproHuman_CL'
  properties: {
    schema: {
      name: 'ReproHuman_CL'
      columns: [
        { name: 'TimeGenerated', type: 'dateTime' }
        { name: 'RawData', type: 'string' }
        { name: 'FilePath', type: 'string' }
        { name: 'Computer', type: 'string' }
        { name: 'RunId', type: 'string' }
        { name: 'TsKst', type: 'string' }
        { name: 'Test', type: 'string' }
        { name: 'Vm', type: 'string' }
        { name: 'Level', type: 'string' }
        { name: 'Message', type: 'string' }
      ]
    }
  }
}

var destinations = {
  logAnalytics: [ { name: 'law', workspaceResourceId: law.id } ]
}

resource dcrEventsRes 'Microsoft.Insights/dataCollectionRules@2023-03-11' = {
  name: 'dcr-repro-events'
  location: location
  tags: tags
  kind: 'Windows'
  properties: {
    description: dcrEvents.description
    streamDeclarations: dcrEvents.streamDeclarations
    dataSources: dcrEvents.dataSources
    destinations: destinations
    dataFlows: dcrEvents.dataFlows
  }
  dependsOn: [ tblEvents ]
}

resource dcrHumanRes 'Microsoft.Insights/dataCollectionRules@2023-03-11' = {
  name: 'dcr-repro-human'
  location: location
  tags: tags
  kind: 'Windows'
  properties: {
    description: dcrHuman.description
    streamDeclarations: dcrHuman.streamDeclarations
    dataSources: dcrHuman.dataSources
    destinations: destinations
    dataFlows: dcrHuman.dataFlows
  }
  dependsOn: [ tblHuman ]
}

resource dcrPerfRes 'Microsoft.Insights/dataCollectionRules@2023-03-11' = {
  name: 'dcr-repro-perf'
  location: location
  tags: tags
  kind: 'Windows'
  properties: {
    description: dcrPerf.description
    dataSources: dcrPerf.dataSources
    destinations: destinations
    dataFlows: dcrPerf.dataFlows
  }
}

output workspaceId string = law.id
output workspaceName string = law.name
output workspaceCustomerId string = law.properties.customerId
output dcrIds array = [ dcrEventsRes.id, dcrHumanRes.id, dcrPerfRes.id ]
