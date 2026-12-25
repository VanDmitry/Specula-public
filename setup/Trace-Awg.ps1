# Apply to a newly vendored copy only. Never edit the module cache.
param([Parameter(Mandatory)][string]$Directory)
$ErrorActionPreference='Stop'
$device=Join-Path $Directory 'vendor/github.com/amnezia-vpn/amneziawg-go/v3/device'
function Read-EngineSource([string]$Name,[string]$Sha){
    $path=Join-Path $device $Name
    if((Get-FileHash -LiteralPath $path).Hash -cne $Sha){throw "Unexpected source revision for $Name"}
    [IO.File]::ReadAllText($path)
}
function Write-EngineSource([string]$Name,[string]$Text){
    [IO.File]::WriteAllText((Join-Path $device $Name),$Text.Replace("`r`n","`n"),[Text.UTF8Encoding]::new($false))
}
$peer=Read-EngineSource 'peer.go' 'F5FF3A404559E8907A870E082154111B97467716C15650697FEE41633263006D'
$timers=Read-EngineSource 'timers.go' 'FE919B9A680F006E49D5868CE30151A2711B01DF31AB9478AB42E2B280E70BB1'
$send=Read-EngineSource 'send.go' '68244AA266A9C04DAF6AD65DC384F7AA331E234027A6D38911FD9F777FE14229'
$head='func (peer *Peer) SendBuffers(buffers [][]byte) error {'
$peer=$peer.Replace($head,@'
func (peer *Peer) h07(k byte) {
    if sink, ok := peer.device.net.bind.(interface { H07Event(byte) }); ok {
        sink.H07Event(k)
    }
}
func (peer *Peer) SendBuffers(buffers [][]byte) error {
    return peer.sendObserved(buffers, -1, false)
}
func (peer *Peer) sendObserved(buffers [][]byte, initiation int, retry bool) error {
'@)
$peer=$peer.Replace("if peer.device.isClosed() {`n`t`treturn nil","if peer.device.isClosed() {`n        if initiation>=0 { if retry { peer.h07(11) } else { peer.h07(10) } }`n`t`treturn nil")
$peer=$peer.Replace('return errors.New("no known endpoint for peer")','if initiation>=0 { if retry { peer.h07(11) } else { peer.h07(10) } }
        return errors.New("no known endpoint for peer")')
$peer=$peer.Replace('err := peer.device.net.bind.Send(buffers, endpoint)',@'
var err error
    if sink, ok := peer.device.net.bind.(interface { H07Send([][]byte, conn.Endpoint, int, bool) error }); ok && initiation>=0 {
        err = sink.H07Send(buffers, endpoint, initiation, retry)
    } else {
        err = peer.device.net.bind.Send(buffers, endpoint)
    }
'@)
$timers=$timers.Replace('func expiredRetransmitHandshake(peer *Peer, d time.Duration) {',"func expiredRetransmitHandshake(peer *Peer, d time.Duration) {`n    peer.h07(1)")
$timers=$timers.Replace('func (peer *Peer) timersHandshakeComplete() {',"func (peer *Peer) timersHandshakeComplete() {`n    peer.h07(7)")
$i=$send.IndexOf('func (peer *Peer) SendHandshakeInitiation(')
$j=$send.IndexOf('func (peer *Peer) SendHandshakeResponse()')
$init=$send.Substring($i,$j-$i)
$init=$init.Replace('SendHandshakeInitiation(isRetry bool) error {',"SendHandshakeInitiation(isRetry bool) error {`n    peer.h07(0)")
$init=$init.Replace("`t`treturn nil","`t`tpeer.h07(2)`n`t`treturn nil")
$init=$init.Replace("`t`treturn err","`t`tif isRetry { peer.h07(11) } else { peer.h07(10) }`n`t`treturn err")
$init=$init.Replace("sendBuffer = append(sendBuffer, buf)`n`terr = peer.SendBuffers(sendBuffer)", 'index := len(sendBuffer)
    sendBuffer = append(sendBuffer, buf)
    err = peer.sendObserved(sendBuffer, index, isRetry)')
if(!$init.Contains('peer.sendObserved(') -or ([regex]::Matches($init,'peer\.h07\(2\)')).Count -ne 2 -or ([regex]::Matches($init,'peer\.h07\(11\)')).Count -ne 2 -or ([regex]::Matches($peer,'peer\.h07\(11\)')).Count -ne 2){throw 'Instrumentation anchors changed'}
Write-EngineSource 'send.go' ($send.Substring(0,$i)+$init+$send.Substring($j))
Write-EngineSource 'peer.go' $peer
Write-EngineSource 'timers.go' $timers
