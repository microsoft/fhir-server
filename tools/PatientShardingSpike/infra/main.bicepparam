// 10-shard performance environment: 10 x 8-vCore Hyperscale shards vs. one 80-vCore Hyperscale baseline.
// Operator-specific values come from environment variables set by scripts/Deploy-ShardingSpike.ps1.
using 'main.bicep'

param location = 'westus2'
param resourceGroupName = readEnvironmentVariable('SPIKE_RESOURCE_GROUP', 'rg-patient-sharding-spike')
param namePrefix = 'shardspike'

param shardCount = 10
param shardServerCount = int(readEnvironmentVariable('SPIKE_SHARD_SERVER_COUNT', '1'))
param deployCommunicationLinks = bool(readEnvironmentVariable('SPIKE_DEPLOY_LINKS', 'true'))
param shardVCores = 8
param catalogVCores = 2
param deployBaseline = true
param baselineVCores = 80
param hyperscaleHardware = 'Gen5'
param bucketCount = 16384

param deployApps = bool(readEnvironmentVariable('SPIKE_DEPLOY_APPS', 'false'))
param imageTag = readEnvironmentVariable('SPIKE_IMAGE_TAG', 'latest')
param appReplicas = 8
// 2 tasks per replica bottlenecked $import well before SQL saturated; 8 x 8 = 64 concurrent tasks.
param taskHostingMaxRunningTaskCount = 8
param appCpu = '4.0'
param appMemory = '8Gi'

param deployLoadClient = true
param loadClientVmSize = 'Standard_D16s_v5'
param sshPublicKey = readEnvironmentVariable('SPIKE_SSH_PUBLIC_KEY', '')
param repoBranch = readEnvironmentVariable('SPIKE_REPO_BRANCH', 'feature/patient-centric-sharding')

param allowedSourceIp = readEnvironmentVariable('SPIKE_ALLOWED_SOURCE_IP', '')
// Comma-separated extra SSH sources (IPs, CIDRs, or service tags).
param sshAllowedSourcePrefixes = map(filter(split(readEnvironmentVariable('SPIKE_SSH_EXTRA_SOURCES', ''), ','), s => !empty(trim(s))), s => trim(s))
param operatorPrincipalId = readEnvironmentVariable('SPIKE_OPERATOR_PRINCIPAL_ID', '')
