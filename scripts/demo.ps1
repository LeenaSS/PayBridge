# Creates one payment per test token and prints the final state of each.
# Usage (stack running):  ./scripts/demo.ps1
param([string]$Api = "http://localhost:5000")

$tokens = "tok_visa", "tok_decline", "tok_insufficient_funds", "tok_fraud", "tok_flaky", "tok_duplicate_webhook"
$created = @()
foreach ($token in $tokens) {
    $body = @{
        merchantId = "merchant_demo"; amount = 49.99; currency = "USD"
        customerReference = "cust_demo_$($token.Substring(4))"; paymentMethodToken = $token
    } | ConvertTo-Json
    $payment = Invoke-RestMethod -Method Post -Uri "$Api/api/payments" -ContentType "application/json" `
        -Headers @{ "Idempotency-Key" = "demo-$token-$([guid]::NewGuid().ToString('N'))" } -Body $body
    $created += [pscustomobject]@{ Token = $token; Id = $payment.id }
    Write-Host "created $($payment.id) with $token"
}

Write-Host "`nwaiting for processing and webhooks..."
Start-Sleep -Seconds 8

foreach ($p in $created) {
    $state = Invoke-RestMethod -Uri "$Api/api/payments/$($p.Id)"
    "{0,-24} {1,-10} {2}" -f $p.Token, $state.status, $state.failureReason
}
Write-Host "`nOpen Jaeger: http://localhost:16686  (service: payment-api, tag: payment.id=<id>)"
