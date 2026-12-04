<#
.SYNOPSIS
    Runs ON a Windows client VM: installs the benchmark lab CA (Key Vault secret bench-mongo-tls-ca, read with the VM's
    managed identity) into LocalMachine\Root, replacing an older CA with the same subject. Prints CA-OK / CA-FAIL.
#>
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$kv = [Environment]::GetEnvironmentVariable('REPRO_KV_NAME', 'Machine')
if (-not $kv) { 'CA-FAIL REPRO_KV_NAME is not set on this VM'; exit 0 }
$pem = $null
for ($i = 0; $i -lt 12 -and -not $pem; $i++) {
    try {
        $tok = (Invoke-RestMethod -Headers @{ Metadata = 'true' } -Uri 'http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fvault.azure.net').access_token
        $pem = (Invoke-RestMethod -Headers @{ Authorization = "Bearer $tok" } -Uri "https://$kv.vault.azure.net/secrets/bench-mongo-tls-ca?api-version=7.4").value
    }
    catch { $err = $_.Exception.Message; Start-Sleep -Seconds 10 }
}
if (-not $pem) { "CA-FAIL Key Vault read: $err"; exit 0 }
$der = [Convert]::FromBase64String((($pem -replace '-----(BEGIN|END) CERTIFICATE-----', '') -replace '\s', ''))
$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 -ArgumentList (, $der)
$store = New-Object System.Security.Cryptography.X509Certificates.X509Store -ArgumentList 'Root', 'LocalMachine'
$store.Open('ReadWrite')
try {
    $old = @($store.Certificates | Where-Object { $_.Subject -eq $cert.Subject -and $_.Thumbprint -ne $cert.Thumbprint })
    foreach ($o in $old) { $store.Remove($o) }
    if (-not @($store.Certificates | Where-Object { $_.Thumbprint -eq $cert.Thumbprint })) { $store.Add($cert) }
}
finally { $store.Close() }
"CA-OK thumbprint=$($cert.Thumbprint) notAfter=$($cert.NotAfter.ToString('yyyy-MM-dd')) replaced=$($old.Count)"
