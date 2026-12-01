// Small development environment: 2 shards on 2 servers (exercises the communication link and
// cross-server elastic transactions), a small baseline, and a few app replicas.
using 'main.bicep'

param location = 'westus2'
param resourceGroupName = readEnvironmentVariable('SPIKE_RESOURCE_GROUP', 'rg-patient-sharding-spike-dev')
param namePrefix = 'spikedev'

param shardCount = 2
param shardServerCount = int(readEnvironmentVariable('SPIKE_SHARD_SERVER_COUNT', '2'))
param deployCommunicationLinks = bool(readEnvironmentVariable('SPIKE_DEPLOY_LINKS', 'true'))
param shardVCores = 2
param catalogVCores = 2
param deployBaseline = true
param baselineVCores = 4
param hyperscaleHardware = 'Gen5'
param bucketCount = 16384

param deployApps = bool(readEnvironmentVariable('SPIKE_DEPLOY_APPS', 'false'))
param imageTag = readEnvironmentVariable('SPIKE_IMAGE_TAG', 'latest')
param appReplicas = 2
param appCpu = '2.0'
param appMemory = '4Gi'

param deployLoadClient = true
param loadClientVmSize = 'Standard_D4s_v5'
param sshPublicKey = readEnvironmentVariable('SPIKE_SSH_PUBLIC_KEY', '')
param repoBranch = readEnvironmentVariable('SPIKE_REPO_BRANCH', 'feature/patient-centric-sharding')

param allowedSourceIp = readEnvironmentVariable('SPIKE_ALLOWED_SOURCE_IP', '')
// Comma-separated extra SSH sources (IPs, CIDRs, or service tags).
param sshAllowedSourcePrefixes = map(filter(split(readEnvironmentVariable('SPIKE_SSH_EXTRA_SOURCES', ''), ','), s => !empty(trim(s))), s => trim(s))
param operatorPrincipalId = readEnvironmentVariable('SPIKE_OPERATOR_PRINCIPAL_ID', '')
