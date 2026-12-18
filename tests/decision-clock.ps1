Add-Type -Path (Join-Path $PSScriptRoot '../Unity/Runtime/QaDecisionClock.cs')
$clock = New-Object Kcccr.QaFramework.QaDecisionClock
for ($tick = 1; $tick -le 36000; $tick++) {
    if ($clock.Tick(0.02, 0.1) -ne ($tick % 5 -eq 0)) {
        throw "Off schedule at physics tick $tick"
    }
}
$clock = New-Object Kcccr.QaFramework.QaDecisionClock
$decisions = 0
for ($tick = 1; $tick -le 500; $tick++) {
    if ($clock.Tick(0.02, 0.05)) { $decisions++ }
}
if ($decisions -ne 200) { throw "Expected 200 decisions, got $decisions" }
Write-Output 'QA decision clock passed 7200 fixed and 200 fractional-interval decisions.'
