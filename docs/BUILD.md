# Сборка и тестирование

Нужны Windows 11 x64 (сборка 22000 или новее), интерактивный рабочий стол, Git, PowerShell 7.5+, SDK .NET 10.0.404 x64. Для вспомогательного механизма AWG нужен Go 1.27.5 x64. WiX CLI 4.0.6 нужен только для установщика. Используйте отдельную виртуальную машину с новым профилем, без рабочих VPN, сертификатов, журналов и заданий планировщика. После загрузки зависимостей отключите внешний доступ. Для локальных тестов оставьте loopback.

## Графика для сборки

Все 189 ресурсов интерфейса находятся в исходном архиве и в Git. Из корня проекта проверьте их пути и SHA-256.

```powershell
./setup/Import-Resources.ps1 -DesktopOnly
```

Четыре значка Iris встраиваются в Desktop. Для работы интерфейса рядом с программой нужны каталоги Art, Gauge и PrecisionAssets из assets/Pilot. Сценарий scripts/publish.ps1 копирует их при создании пакета. Для отладки из bin используйте команды ниже. [Условия использования графики и названия](../ASSETS-LICENSE.md).

## Подготовка

Установите инструменты с официальных сайтов [Git](https://git-scm.com/download/win), [PowerShell](https://github.com/PowerShell/PowerShell/releases), [.NET](https://dotnet.microsoft.com/download/dotnet/10.0) и [Go](https://go.dev/dl/). В новом сеансе pwsh из корня проекта проверьте версии и загрузите зависимости. Для сборки приложения достаточно распаковать исходный ZIP. Для сборки установщика нужен Git с чистым коммитом.

```powershell
dotnet --version
go version
dotnet restore Specula.slnx --locked-mode
dotnet restore tests/Specula.Receiver.Tests
dotnet restore tests/Iris.Tests
dotnet restore tools/Specula.C4
dotnet restore src/Specula.Physical -r win-x64 --locked-mode
# Только при наличии полного комплекта для установщика
if (Test-Path ./assets/Initium) {
    dotnet tool install wix --version 4.0.6 --tool-path "$PWD/../wix"
    dotnet restore setup/Shell/Setup.csproj -r win-x64 --locked-mode
    dotnet restore setup/Tests/Tests.csproj -p:InitiumArt="$PWD/assets/Initium"
}
foreach ($project in 'Desktop','Cli') {
    dotnet restore "src/Specula.$project" -r win-x64 --locked-mode
}
Push-Location tools/awg-control
go mod download
go mod verify
Pop-Location
```

Контрольные суммы Go проверяются по go.sum. Для пакета WiX, вспомогательного EXE и изображений сборка проверяет закреплённые SHA-256. В случае расхождения остановитесь и выясните причину. Для повторного запуска используйте новый каталог.

## Сборка и проверки

```powershell
dotnet build Specula.slnx -c Debug --no-restore
dotnet test tests/Specula.Tests -c Debug --no-build
dotnet test tests/Specula.Receiver.Tests -c Debug --no-restore
dotnet run --project tests/Iris.Tests --no-restore -- "$PWD/../iris"
dotnet build tools/Specula.C4 --no-restore
./tools/Specula.C4/review.ps1 -Executable ./tools/Specula.C4/bin/Debug/net10.0/Specula.C4.exe -Destination ../demo
Push-Location tools/awg-control
go test ./...
Pop-Location
```

Тесты приёмника используют локальные сокеты. Три дополнительных сценария SSH требуют Windows, отдельного Python-окружения с пакетами из tools/c6/u07/requirements.txt и флага SPECULA_U07_LAB=1. По умолчанию они пропускаются. Для Iris нужны обычные права текущего пользователя на события Windows. В ограниченной песочнице доступ к мьютексам и списку TCP-сокетов может быть запрещён.

## Изолированный запуск

Из корня проекта выполните команды ниже в новом сеансе pwsh. Нужен свежий каталог без bin/obj. Создаётся временная копия исходников с подменой источника данных. Команды работают из распакованного ZIP или из Git. В ней отсутствует адаптер автозапуска Windows. После двух запусков тест завершает сбор и проверяет освобождение блокировок.

```powershell
$work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
$stand = "$work/stand"
New-Item -ItemType Directory -Path $work | Out-Null
Copy-Item -LiteralPath ./src,./tests,./setup,./assets,./global.json,./Directory.Build.props -Destination $work -Recurse
& "$work/setup/Import-Resources.ps1" -DesktopOnly
Copy-Item "$work/tests/Headless/RuntimePaths.fixture" "$work/src/Specula.Core/Runtime/RuntimePaths.cs" -Force
dotnet publish "$work/src/Specula.Cli" -c Debug -r win-x64 --self-contained false -o "$stand/CLI"
dotnet publish "$work/tests/Specula.Pilot.Tests" -c Debug -r win-x64 --self-contained false -p:PilotRuntime=true -o "$stand/Desktop"
Copy-Item "$work/assets/Pilot/*" "$stand/Desktop" -Recurse
& "$work/tests/Headless/Test-Headless.ps1" -Stand $stand
```

Стенд запускает окна за пределами экрана. Для просмотра синтетического журнала в обычном окне используйте сборку Debug из дерева проекта. Укажите пустой отдельный каталог для настроек интерфейса. Запуск с --data читает журнал в режиме просмотра.

```powershell
$env:SPECULA_D01_HOME = "$work/preview"
$desktop = "$PWD/src/Specula.Desktop/bin/Debug/net10.0-windows10.0.19041.0"
Copy-Item ./assets/Pilot/* $desktop -Recurse -Force
& "$desktop/Specula.exe" --data "$stand/State/journal"
```

Для проверки WPF используйте аналогичный путь к tests/Specula.Pilot.Tests/bin/Debug/net10.0-windows10.0.19041.0 и скопируйте туда assets/Pilot. Запустите Specula.Pilot.Tests.exe с --consent, --indicator и новым путём отчёта, --parameters и новым каталогом либо --data и абсолютным путём к синтетическому журналу с измерениями. Для полного прогона нужен журнал с заполненными каналами. Тест создаёт results/fixture с синтетическими данными. Для повторного прогона перенесите results в другой каталог и передайте путь к сохранённому fixture. Снимки и журналы держите вне Git.

## Инженерная сборка установщика

Установщик не входит в исходный выпуск. Для этой проверки нужны ещё 40 ресурсов Initium и отдельные права на их использование. При наличии разрешения и полного архива ресурсов добавьте недостающие файлы Initium командой `./setup/Import-Resources.ps1 -Archive ../SPECULA-0.1.42-resources.zip`. Графика Pilot и Iris проверяется по описи. Для сборки из ZIP сначала создайте локальный Git-коммит.

```powershell
./setup/Prepare-Art.ps1 -VerifyOnly -Out ./assets/Initium
./setup/Build.ps1 -Out "$PWD/../package" -Wix "$PWD/../wix/wix.exe" -Offline
Get-FileHash ../package/delivery/*.exe -Algorithm SHA256
```

Сценарий собирает код и значки Iris из HEAD с проверенными ресурсами Pilot и Initium, выполняет тесты оболочки, проверяет MSI и пишет build.json. В каталоге delivery сохраняются также лицензия и сторонние уведомления. Выходной EXE предназначен для инженерных проверок. Используйте только новую виртуальную машину, без прежней установки SPECULA. Проверьте сумму по build.json. Для пробной установки используйте локальную учётную запись без прав администратора. При первом запуске ознакомьтесь с условиями участия. Согласие запускает локальный сбор и может включить вход в систему через планировщик. Отключите автозапуск в настройках. Для завершения выберите «Остановить наблюдение и выйти» в трее. Обычное закрытие окна оставляет сбор активным. Сборку с RuntimePaths.fixture запрещено упаковывать.
