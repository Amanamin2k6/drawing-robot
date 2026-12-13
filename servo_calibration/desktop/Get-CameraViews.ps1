[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$OutputPath
)

$ErrorActionPreference = 'Stop'
$pipe = [System.IO.Pipes.NamedPipeClientStream]::new('.', 'DrawingRobot.CameraViews',
    [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::Asynchronous)
$timeout = [System.Threading.CancellationTokenSource]::new()

function Read-Bytes([byte[]]$Buffer) {
    $offset = 0
    while ($offset -lt $Buffer.Length) {
        $count = $pipe.ReadAsync($Buffer, $offset, $Buffer.Length - $offset, $timeout.Token).GetAwaiter().GetResult()
        if ($count -eq 0) { throw 'The camera window closed before sending a complete frame.' }
        $offset += $count
    }
}

try {
    try { $pipe.Connect(1500) }
    catch [System.TimeoutException] { throw 'Open Cameras in Drawing Robot, then choose Share locally.' }
    $timeout.CancelAfter(2500)
    $header = [byte[]]::new(4)
    Read-Bytes $header
    $length = [BitConverter]::ToInt32($header, 0)
    if ($length -lt 0 -or $length -gt 4MB) { throw 'The camera window returned an invalid frame size.' }
    $frame = [byte[]]::new($length)
    Read-Bytes $frame
    $pipe.WriteByte(1)
    if ($length -eq 0) { throw 'No recent camera pair is available. Check that both previews and sharing are on.' }
    $path = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
    [System.IO.File]::WriteAllBytes($path, $frame)
    Get-Item -LiteralPath $path
}
finally {
    $pipe.Dispose()
    $timeout.Dispose()
}
