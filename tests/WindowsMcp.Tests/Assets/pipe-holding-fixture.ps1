# P1-X1 / P8-C pipe-holding fixture (docs/plans/P1-process-lifecycle.md, "The pipe-holding fixture").
# Starts a child with 'cmd /c start /b' so it inherits the redirected stdout/stderr and holds the
# pipe ~20 s after this script exits, identifies it by a marker on its command line (never by
# name alone), prints 'FIXTURE-CHILD pid=<n> created=<UTC ISO-8601>' then 'done', and exits 0.
# If the child cannot be found within 5 s it prints 'FIXTURE-CHILD missing' and exits 3.
# Proven 20/20 in step 0. Tests build variants of it with PipeHoldingFixture (Fixtures/).

$marker = 'wmcp-fixture-' + [guid]::NewGuid().ToString('N')
cmd /c "start /b powershell -NoProfile -Command `"Start-Sleep 20 # $marker`""
$deadline = (Get-Date).AddSeconds(5)
$child = $null
while (-not $child -and (Get-Date) -lt $deadline) {
    $child = Get-CimInstance Win32_Process | Where-Object { $_.CommandLine -and $_.CommandLine.Contains($marker) -and $_.Name -eq 'powershell.exe' } | Select-Object -First 1
    if (-not $child) { Start-Sleep -Milliseconds 100 }
}
if (-not $child) { 'FIXTURE-CHILD missing'; exit 3 }
'FIXTURE-CHILD pid={0} created={1}' -f $child.ProcessId, $child.CreationDate.ToUniversalTime().ToString('o')
'done'

