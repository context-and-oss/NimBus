// One app's deployment secrets (production hardening part 3). With a vault, each secret is
// written to it and the returned app settings are Key Vault references; App Service resolves
// them with the app's managed identity. Without a vault, the returned settings carry the
// values themselves, as before. Every secret an entry template puts in an app setting goes
// through this module, so no secure parameter reaches an app setting as a literal while the
// vault is on (BicepKeyVaultSecretSyncTests).
//
// Deploy this module at the vault's resource group.

// Empty means no vault.
param vaultName string = ''

// { secretName: value }. Secret names: letters, digits and hyphens.
@secure()
param secretValues object

// { appSettingName: secretName }. Several settings may carry the same secret.
param settingSecretNames object

var useKeyVault = !empty(vaultName)

resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = if (useKeyVault) {
  name: vaultName
}

// ARM writes secrets through the Key Vault control plane, which the vault firewall does not
// filter. Each deployment stores the current value; App Service follows the latest version.
resource secrets 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = [for secret in items(secretValues): if (useKeyVault) {
  parent: vault
  name: secret.key
  properties: {
    value: secret.value
    contentType: 'NimBus deployment secret'
  }
}]

var referenceSettings = toObject(items(settingSecretNames), setting => setting.key, setting => '@Microsoft.KeyVault(VaultName=${vaultName};SecretName=${setting.value})')
var literalSettings = toObject(items(settingSecretNames), setting => setting.key, setting => secretValues[setting.value])

// Secure because, without a vault, the settings are the secrets themselves.
@secure()
output settings object = useKeyVault ? referenceSettings : literalSettings
