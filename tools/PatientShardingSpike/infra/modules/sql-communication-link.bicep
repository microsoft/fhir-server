// Communication link between two logical servers in the same subscription. Elastic database
// transactions that span the servers require it. ARM equivalent of New-AzSqlServerCommunicationLink.
// The link is a relationship between the pair, so one link per unordered pair is enough.

param serverName string
param partnerServerName string

resource server 'Microsoft.Sql/servers@2023-08-01' existing = {
  name: serverName
}

#disable-next-line BCP081
resource link 'Microsoft.Sql/servers/communicationLinks@2014-04-01' = {
  parent: server
  name: 'link-${partnerServerName}'
  properties: {
    partnerServer: partnerServerName
  }
}
