param([switch]$Test, [switch]$SpeechTest)
$ErrorActionPreference = 'Stop'
Push-Location -LiteralPath $PSScriptRoot
try {
    $fx = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319'
    $compiler = Join-Path $fx 'csc.exe'
    $wpf = @("/reference:$fx\WPF\PresentationCore.dll", "/reference:$fx\WPF\PresentationFramework.dll",
             "/reference:$fx\WPF\WindowsBase.dll", '/reference:System.Xaml.dll')
    $assets = @('/win32icon:src\app.ico','/resource:src\Main.xaml,Main.xaml','/resource:src\Library.xaml,Library.xaml','/resource:src\app.ico,app.ico')
    $engine = @('src\Audio.cs','src\Recorder.cs')
    $view = @('src\Program.cs','src\Levels.cs','src\Library.cs','src\Captions.cs','src\TranscriptPane.cs','src\Transcription.cs','src\SpeakerNames.cs')
    function Invoke-RecorderCompile([string[]] $Options) {
        & $compiler /nologo /codepage:65001 /platform:x64 /optimize+ @Options
        if ($LASTEXITCODE -ne 0) { throw "Compiler failed ($LASTEXITCODE)" }
    }
    function Invoke-RecorderTest([string] $Name, [string[]] $Options) {
        $exe = "build\$Name.exe"
        Invoke-RecorderCompile (@('/target:exe',"/out:$exe") + $Options)
        & ".\$exe"
        if ($LASTEXITCODE -ne 0) { throw "$Name failed ($LASTEXITCODE)" }
    }
    Invoke-RecorderCompile (@('/target:winexe','/out:Звукозапись.exe','src\Wasapi.cs') + $engine + $view + $assets + $wpf)
    if ($Test -or $SpeechTest) {
        New-Item -ItemType Directory -Path build -Force | Out-Null
    }
    if ($Test) {
        Invoke-RecorderTest AudioTests @('src\Audio.cs','tests\AudioTests.cs')
        Invoke-RecorderTest RecorderTests ($engine + @('tests\RecorderTests.cs'))
        Invoke-RecorderTest TranscriptionTests ($wpf + @('src\Transcription.cs','src\Captions.cs','src\SpeakerNames.cs','tests\TranscriptionTests.cs'))
        Invoke-RecorderTest IdleTest ($wpf + @('tests\ViewTests.cs'))
        Invoke-RecorderTest ViewTests ($wpf + $assets + $engine + $view + @('tests\RecorderTests.cs','tests\ViewTests.cs','/define:UI_TEST','/main:MeetingAudio.ViewTests'))
        Invoke-RecorderTest PlayerTests ($wpf + $assets + $engine + $view + @('tests\RecorderTests.cs','tests\PlayerTests.cs','/define:UI_TEST','/main:MeetingAudio.PlayerTests'))
    }
    if ($SpeechTest) {
        if (-not (Test-Path -LiteralPath 'build\Проверка речи.wav')) {
            Invoke-RecorderTest Sample ($wpf + @("/reference:$fx\WPF\System.Speech.dll",'src\Audio.cs','tests\Sample.cs'))
        }
        Invoke-RecorderTest LibraryAsrTests ($wpf + $assets + $engine + $view + @('tests\RecorderTests.cs','tests\LibraryAsrTests.cs','/define:UI_TEST','/main:MeetingAudio.LibraryAsrTests'))
        Invoke-RecorderTest AsrIntegration ($wpf + $assets + $engine + $view + @('tests\RecorderTests.cs','tests\AsrIntegration.cs','/define:UI_TEST','/main:MeetingAudio.AsrIntegration'))
    }
} finally {
    Pop-Location
}
