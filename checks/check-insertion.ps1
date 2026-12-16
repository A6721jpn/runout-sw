# Run in Windows PowerShell with the DLL from an isolated build.
param([Parameter(Mandatory)][string]$DllPath)

$ErrorActionPreference = 'Stop'
$dll = Get-Item -LiteralPath $DllPath
$assembly = [Reflection.Assembly]::LoadFrom($dll.FullName)
if ($assembly.Location -ne $dll.FullName) {
    throw "Loaded a different DLL: $($assembly.Location)"
}

$internalStatic = [Reflection.BindingFlags]'Static, NonPublic'
$plans = $assembly.GetType('RunoutSw.Plans', $true)
$parse = $plans.GetMethod('Parse', $internalStatic)
$insertionPlan = $assembly.GetType('RunoutSw.InsertionPlan', $true)
$positions = $insertionPlan.GetMethod('Positions', $internalStatic)

function Assert-Numbers([double[]]$Actual, [double[]]$Expected, [string]$Case) {
    if ($Actual.Count -ne $Expected.Count) {
        throw "${Case}: expected [$($Expected -join ', ')], got [$($Actual -join ', ')]."
    }
    for ($i = 0; $i -lt $Expected.Count; $i++) {
        if (-not ([Math]::Abs($Actual[$i] - $Expected[$i]) -le 1e-9)) {
            throw "${Case}: expected [$($Expected -join ', ')], got [$($Actual -join ', ')]."
        }
    }
}

$legacyJson = @'
{
  "Version": 1,
  "Document": "Legacy.SLDASM",
  "Configuration": "Default",
  "Steps": [{"Id":"step","Moving":"gauge-1","X":0,"Y":0,"Z":1,"TravelMm":30}],
  "Poses": [{"Id":"pose","Moving":"gauge-1","Zmm":-29.382}]
}
'@
$legacy = $parse.Invoke($null, [object[]]@($legacyJson))
if ($legacy.Version -ne 1 -or $null -ne $legacy.Insertion -or
    $legacy.Steps.Count -ne 1 -or $legacy.Poses.Count -ne 1 -or
    $legacy.Steps[0].Moving -ne 'gauge-1' -or $legacy.Poses[0].Moving -ne 'gauge-1') {
    throw 'Version 1 plan lost its saved settings.'
}
Assert-Numbers -Actual @($legacy.Steps[0].Z, $legacy.Steps[0].TravelMm, $legacy.Poses[0].Zmm) `
    -Expected (1, 30, -29.382) -Case 'Legacy pull-out and pose'

$insertionJson = @'
{
  "Version": 1,
  "Insertion": {
    "Moving": "gauge-1",
    "Targets": ["body-1", "side-1"],
    "Direction": [0, 0, -2],
    "FromSeated": true,
    "LengthMm": 30,
    "PositionsMm": [30, 29.382, 0, 29.382]
  }
}
'@
$seatedOptions = $parse.Invoke($null, [object[]]@($insertionJson)).Insertion
Assert-Numbers ([RunoutSw.InsertionMath]::OffsetMm($seatedOptions, 0)) (0, 0, 30) 'Seated model at insertion start'
Assert-Numbers ([RunoutSw.InsertionMath]::OffsetMm($seatedOptions, 29.382)) (0, 0, 0.618) 'Seated model with 0.618 mm remaining'
Assert-Numbers ([RunoutSw.InsertionMath]::OffsetMm($seatedOptions, 30)) (0, 0, 0) 'Seated model at seat'

$seatedOptions.FromSeated = $false
Assert-Numbers ([RunoutSw.InsertionMath]::OffsetMm($seatedOptions, 0)) (0, 0, 0) 'Separated model at insertion start'
Assert-Numbers ([RunoutSw.InsertionMath]::OffsetMm($seatedOptions, 29.382)) (0, 0, -29.382) 'Separated model near contact'
Assert-Numbers ($positions.Invoke($null, [object[]]@($seatedOptions))) (0, 29.382, 30) 'Duplicate specified positions'

$rangeJson = $insertionJson.Replace('"PositionsMm": [30, 29.382, 0, 29.382]', '"StartMm": 0, "EndMm": 30, "PitchMm": 8')
$rangeOptions = $parse.Invoke($null, [object[]]@($rangeJson)).Insertion
Assert-Numbers ($positions.Invoke($null, [object[]]@($rangeOptions))) (0, 8, 16, 24, 30) 'End off the pitch grid'
$rangeOptions.EndMm = 0.3
$rangeOptions.PitchMm = 0.1
Assert-Numbers ($positions.Invoke($null, [object[]]@($rangeOptions))) (0, 0.1, 0.2, 0.3) 'End on the pitch grid'

$poseStatus = $assembly.GetType('RunoutSw.InsertionContact', $true).GetMethod('PoseStatus', $internalStatic)
$clearStart = [Activator]::CreateInstance($assembly.GetType('RunoutSw.Finding', $true), $true)
$clearStart.Interference = $false
$clearStart.DistanceLowerBoundMm = 2.0
if ($poseStatus.Invoke($null, [object[]]@($clearStart, 1.0)) -ne 'Pass' -or
    $poseStatus.Invoke($null, [object[]]@($clearStart, 3.0)) -ne 'Unknown' -or $null -ne $clearStart.DistanceMm) {
    throw 'An implicit start must use a bound only to prove sufficient clearance.'
}
$clearStart.DistanceLowerBoundMm = 1e-7
if ($poseStatus.Invoke($null, [object[]]@($clearStart, 0.0)) -ne 'Unknown') {
    throw 'A bound at the contact tolerance cannot rule out contact.'
}

Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

public static class InspectionCancellationCheck
{
    private static IEnumerable<string> Capture(Action launch, Action dispose)
    {
        try
        {
            launch();
            yield return "Geometry running";
            throw new InvalidOperationException("Resumed capture after cancellation.");
        }
        finally { dispose(); }
    }

    public static void Verify(Assembly assembly)
    {
        var method = assembly.GetType("RunoutSw.InspectionHost", true)
            .GetMethod("CaptureBatch", BindingFlags.Static | BindingFlags.NonPublic);
        using (var cancellation = new CancellationTokenSource())
        {
            var geometry = new TaskCompletionSource<bool>();
            Task pending = null;
            bool disposed = false;
            bool canceled = false;
            var capture = Capture(() => { pending = geometry.Task; cancellation.Cancel(); }, () => disposed = true).GetEnumerator();
            using (capture)
            {
                var args = new object[] { capture, new Func<Task>(() => pending), cancellation.Token,
                    new Func<string, bool>(message => { throw new InvalidOperationException("Updated canceled progress."); }) };
                if ((bool)method.Invoke(null, args) || pending != geometry.Task || disposed || (bool)method.Invoke(null, args))
                    throw new InvalidOperationException("Cancellation must leave capture suspended while geometry is running.");

                geometry.SetResult(true);
                try { method.Invoke(null, args); }
                catch (TargetInvocationException error)
                {
                    if (!(error.InnerException is OperationCanceledException)) throw;
                    canceled = true;
                }
            }
            if (!canceled || !disposed)
                throw new InvalidOperationException("Cancellation must permit disposal once the worker has settled.");
        }
    }
}
'@
[InspectionCancellationCheck]::Verify($assembly)

Write-Output "Insertion checks passed for $($dll.FullName)"
