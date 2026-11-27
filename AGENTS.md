# AGENTS.md — Agent Rules (NBTExplorer → Android APK)

Правила для AI-агентов в этом проекте: модернизировать легаси-кодовую базу NBTExplorer (WinForms, .NET Framework 2.0) на **.NET 8** и выпустить **Android APK** (`net8.0-android`, C#, нативные Android-view). Десктопная WinForms-сборка сохраняется как референс-реализация и как средство headless-проверок модели.

Целевой функциональный уровень Android-версии — **паритет с десктопом** (дерево NBT, все типы тегов, region/cubic-region, поиск и замена с правилами, фильтры, hex-редактор, JSON-экспорт через NBTUtil).

## Карта документации

| Файл | Роль |
| ---- | ---- |
| `report.md` | База знаний: архитектура (as-is / to-be), статус сборки, заметки по портированию Substrate и Android, **Pitfalls & dead ends** — читать первым |
| `AGENTS.md` | Этот файл: правила, окружение, команды сборки, ground truth |
| `README.md` | Внешнее описание продукта (наследие upstream) — обновлять только при смене поддержки платформ |
| `examples/` | Референсные `AGENTS.md` других проектов (образец структуры документов). **Только чтение, в сборку не входит, не редактировать** |

## Documentation discipline

- В НАЧАЛЕ любой задачи читать все релевантные `.md` проекта (начинать с `report.md`).
- ПОСЛЕ завершения — обновлять затронутые документы, чтобы факты (пути, версии, хеши, команды) оставались актуальными; никаких устаревших путей/хеши.
- Документы хранят **ФИНАЛЬНЫЕ ФАКТЫ + ЛОВУШКИ (pitfalls)** — без истории и без пересказа процесса.
- Новые находки/ловушки → `report.md`, раздел «Pitfalls & dead ends».
- Язык документации и общения с пользователем — русский (термины/API/команды — как в оригинале).

## Subagent discipline

Всегда использовать **CONTINUABLE** субагентов (`run_in_background: true`). НИКОГДА не использовать ONE-SHOT субагентов. Субагенты запускать **последовательно, без параллельных задач**.

- Одна задача на субагента, спецификация самодостаточная (точные пути, список файлов, ожидаемые команды/результаты).
- Координатор **не имплементит** — только read-only разведка (чтение кода, поиск), установка/проверка тулчейна, сборка-верификация артефактов (APK, `aapt`, `adb`), коммиты.
- Субагентам разрешено **собирать код внутри workspace**: `. .\scripts\env.ps1` затем `dotnet build … -m:1 -nr:false` (иначе многоузловой MSBuild молча умирает). Запрещено: установка тулчейна, скачивание пакетов, любая запись вне workspace, `git commit/push`.
- Сборочные ошибки, требующие сетевой установки пакетов или записи вне workspace, возвращаются координатору.
- Каждой задаче — явный чек-лист приёмки в конце промпта.

## Engineering principles

- Верификация на уровне артефактов, а не «запустилось»: коды возврата `dotnet build`, наличие/параметры APK через `aapt dump badging`, установка на устройство/эмулятор через `adb install` + `logcat`, результаты unit-тестов.
- Headless-тесты (`Tests/`) — главный способ доказать корректность модели NBT до и независимо от UI: реальные фикстуры (`level.dat`, `*.mca`, `*.mcr`, cubic, `.schematic`, `idcounts.dat`) read → mutate → write → re-read.
- Единственный источник истины по фактам инструментов — `report.md`.
- Откат/повтор одной и той же ошибки запрещён: прежде чем пробовать новый путь, проверить «Pitfalls & dead ends» в `report.md`.
- Легаси-файлы не удалять без решения задачи: мёртвый код (MonoMac) помечать в документе и исключать из csproj, а не стирать.
- Коммит после каждой завершённой фазы (`git` — в репозитории `origin = https://github.com/Spectralon/NBTExplorer-apk.git`).

## Целевая архитектура (to-be)

| Проект | TFM | Назначение |
| ------ | --- | ---------- |
| `Substrate/Substrate.csproj` | `net8.0` | vendored-исходники Substrate (MIT, `minecraft-dotnet/Substrate`, `SubstrateCS/Source/**`) вместо бинаря `References/Substrate.dll` |
| `NBTModel/NBTModel.csproj` | `net8.0;net8.0-android` | платформо-независимая модель (деревья DataNode, region-узлы, поиск, пути) — переиспользуется desktop и Android как есть; SDK-style, версия 1.1.0.0 из легаси `Properties/AssemblyInfo.cs` (`GenerateAssemblyInfo=false`), `ProjectReference` на Substrate |
| `NBTUtil/NBTUtil.csproj` | `net8.0` | консольный инструмент (печать/JSON-экспорт) — headless-проверка модели |
| `NBTExplorer/NBTExplorer.csproj` | `net8.0-windows` | WinForms-десктоп (референс UI и поведение) |
| `NBTExplorer.Android/` | `net8.0-android` | Android-приложение: `MainActivity`, браузер файлов, дерево NBT (RecyclerView), диалоги редактирования, поиск/замена, hex-представление |
| `Tests/` | `net8.0` | автотесты модели + фикстуры: `Tests\NBTModel.Tests` — SDK-style, `OutputType=Exe`, `AssemblyName=NBTModelTests`, собственный мини-раннер (`Harness.cs`/`Program.cs`), **без NuGet/`PackageReference`**, только `ProjectReference` на `NBTModel`; фикстуры `Tests\Fixtures\Substrate.Tests\**` (25 файлов, 174 645 B) + манифест sha256 `Tests\Fixtures\FIXTURES.md`; обёртка `Tests\run.ps1`. Покрыто ядро (S4a): round-trip NBT-файлов, дифференциальная сверка с легаси-бинарём (20 файлов), region `.mca` (чтение + удаление чанка). Не покрыто (S4b): cubic, schematic, поиск/замена, фильтры, clipboard, tag-mapping. В `NBTExplorer.sln` не добавлен (solution целиком не собирается, S5) |

Легаси, исключаемое из сборки (файлы остаются в репозитории): `NBTExplorer/NBTExplorerMac.csproj` и `NBTExplorer/Mac/**` (MonoMac, не переносится), `NBTExplorer.Installer/**` (WiX, только Windows), `References/Substrate.dll` (ориентир API и эталон ИСПОЛНЕНИЯ для дифференциальных тестов wire-формата; из собираемых проектов на него не ссылается никто, кроме легаси `NBTExplorer/NBTExplorer.csproj` и мёртвого `NBTExplorer/NBTExplorerMac.csproj`).

## Команды сборки

Инструментарий лежит в workspace (`.tools\dotnet8` — .NET SDK 8.0.428 с workload `android`, `.tools\android-sdk` — platform API 34 + build-tools 34.0.0). Любая сборка начинается с инициализации окружения; **MSBuild всегда однопоточно** (`-m:1 -nr:false`), иначе в DSH-песочнице сборка падает без текста ошибки.

```powershell
. .\scripts\env.ps1            # DOTNET_ROOT, ANDROID_HOME, JAVA_HOME, NuGet/TEMP в workspace

# Восстановление/сборка всей системы проектов
dotnet build NBTExplorer.sln -c Release -m:1 -nr:false

# Только Android APK
dotnet publish NBTExplorer.Android/NBTExplorer.Android.csproj -c Release -f net8.0-android -m:1 -nr:false

# Проверка параметров APK
& "$env:ANDROID_HOME\build-tools\34.0.0\aapt.exe" dump badging dist\apk\NBTExplorer.apk

# Установка и запуск на устройстве / AVD `nbte` (см. scripts/emulator.ps1)
& "$env:ANDROID_HOME\platform-tools\adb.exe" install -r dist\apk\NBTExplorer.apk
& "$env:ANDROID_HOME\platform-tools\adb.exe" logcat -d -s NBTExplorer

# Автотесты модели (свой мини-раннер, без NuGet и без `dotnet test`)
.\Tests\run.ps1                     # сборка + полный прогон; exit code = код прогона
.\Tests\run.ps1 -Filter Region      # только RegionFileTests
.\Tests\run.ps1 -List               # список тестов
.\Tests\run.ps1 -SkipBuild          # прогон без пересборки
```

Сборка solution целиком (`dotnet build NBTExplorer.sln`) сейчас падает только на легаси: `MSB3644` (нет reference-сборок `.NETFramework,Version=v2.0` в `NBTExplorer\NBTExplorer.csproj`) и `warning NU1503` (у WiX-проекта `NBTExplorer.Installer.wixproj` нет restore-цели) — это лечится на фазе перевода десктопа, а не в `Tests/`; тестовый проект в solution не подключён, он собирается напрямую.

Готовые APK-артефакты складывать в `dist\apk\` (gitignored) с версией в имени файла.

## Environment (this machine)

- Shell: `pwsh` = PowerShell 7.6.9 portable (`C:\Users\USER\.dsh\tools\pwsh7`), персистентно в user PATH. `powershell.exe` 5.1 не использовать (ACP-дефолты файлов, ломает вложенные кавычки).
- Рабочий .NET: `.tools\dotnet8` — SDK `8.0.428` с установленным workload `android` (манифест `34.0.154/8.0.100`). Системный `C:\Program Files\dotnet` (SDK `8.0.428`, `10.0.404`) для Android-сборки непригоден: workload туда поставить нельзя, `global.json` закрепляет band 8.
- Рабочий Android SDK: `.tools\android-sdk` (`platforms\android-34`, `build-tools\34.0.0`, `platform-tools\`). Системный `C:\Users\USER\AppData\Local\Android\Sdk` содержит `build-tools` 35/36/36.1/37, `platforms` android-35/36/36.1, `emulator`, `ndk`, `system-images`, но **не доступен на запись** из агента — использовать только для emulator/AVD и чтения.
- JDK: для Android-сборки `C:\Program Files\Java\jdk-17` (ставится в `JAVA_HOME` через `scripts/env.ps1`); `java` в PATH — JDK 27, для Android-тулзов не использовать.
- AVD: рабочий — `nbte` внутри workspace (`ANDROID_AVD_HOME = <ws>\.tools\avd`, есть `<ws>\.tools\avd\nbte.ini` и `nbte.avd`), создаётся/запускается скриптом `scripts\emulator.ps1` (`-Create`, запуск без параметров = headless с логом `.tmp\emulator.log`, `-Probe`, `-Stage`, `-Kill`); бинари `emulator.exe`/`adb.exe`/`avdmanager.bat` берутся из системного SDK (только чтение), домашние каталоги пересаются в `<ws>\.tmp\home`. `%USERPROFILE%\.android\avd` (в т.ч. чужой `ExpoAVD`) для агента недоступен на запись — не использовать. `adb` (TCP 5037) внутри песочницы работает; подтверждение смоук-среды — `report.md` §5.
- Git 2.46: сетевые операции (`clone/fetch/ls-remote`) в песочнице падают (`sh.exe: couldn't create signal pipe, Win32 error 5`). Локальные `status/log/commit` работают. Загрузка внешних источников — `node` fetch + `tar`.
- Сеть: `node`/`python`/`dotnet` (NuGet) ходят в HTTPS из песочницы нормально; `curl.exe`/`Invoke-WebRequest` (Schannel) — `SEC_E_NO_CREDENTIALS`. `NU1301` у `dotnet restore` означает не сеть, а запрет на запись кэша в `%LOCALAPPDATA%\NuGet` — лечить `NUGET_PACKAGES` + `NUGET_HTTP_CACHE_PATH` в workspace.
- DSH file sandbox: `workspace-write`, и **запись вне workspace запрещена даже с `sandbox_permissions: danger-full-access`** (это границы ОС-ACL/песочницы, а не approvals). Все инструменты, кэши, NuGet, TEMP, keystore — только внутри `E:\dev\C#\NBTExplorer-apk`.
- Node v24 и Python 3.11 в PATH. Node ≥ 19 не запускает `.cmd`-шимы без shell — вызывать `node.exe`/`npm.cmd` напрямую либо обходить через прямые вызовы.
- Диск: `E:` ~134 ГБ свободно, `C:` ~80 ГБ. Тулчейн-артефакты (`.tools/`, `dist/`, `bin/`, `obj/`, `.tmp/`) держать внутри workspace и в `.gitignore`.

## Ground truth (this project)

- Upstream-форк: `jaquadro/NBTExplorer` (MIT, ветка `master`, HEAD upstream `15b1b28` = HEAD нашей ветки на момент старта).
- Легаси-бинарь NBT-библиотеки `References\Substrate.dll` (353 792 B): `BD27F3309530A1937B068E6B9F1B5663BF5E28E4619EF25724A3290EB491E765` — единственный нетекстовый бинарь в репозитории, целевой ориентир API (`Substrate.Nbt`, `Substrate.Core`).
- Исходники Substrate: `https://github.com/minecraft-dotnet/Substrate` (бывший `jaquadro/Substrate`), MIT, ветка `master`, layout `SubstrateCS/Source/**` + `SubstrateCS/Vendor/DotNetZip/Zlib/**`. Ссылка solution на отсутствующий `..\Substrate\SubstrateCS\Substrate (NET2).csproj` (GUID `{AFE30E14-3F2F-4461-9F7D-147AB4DCA4C3}`) из `NBTExplorer.sln` удалена; вместо неё в solution подключён `Substrate\Substrate.csproj`.
- Проекты: `NBTModel` — SDK-style, `net8.0;net8.0-android`, `RootNamespace=NBTExplorer.Model`, сборка `NBTModel.dll` `1.1.0.0` (`net8.0`-flavor с `WINDOWS`, `net8.0-android`-flavor с авто-`ANDROID`); `Substrate` — SDK-style `net8.0`; `NBTUtil` — SDK-style `net8.0` (`OutputType=Exe`, `GenerateAssemblyInfo=false` → сборка `NBTUtil.dll` `1.0.1.0` из легаси `Properties/AssemblyInfo.cs`), единственный reference — `ProjectReference` на `NBTModel` (Substrate транзитивен, `ProjectReference`/`<Reference>` на Substrate в `NBTUtil` нет), легаси `App.config` в csproj не подключён. Ещё легаси net2.0 (не собирается): `NBTExplorer` (WinExe, WinForms), `NBTExplorer.Installer` (WiX), `NBTExplorer/NBTExplorerMac.csproj` (MonoMac, в solution не подключён).
- Артефакты `NBTUtil` (чистые сборки `-m:1 -nr:false`, git-revision в версию не встраивается): `NBTUtil\bin\Release\net8.0\NBTUtil.dll` 31 232 B sha256 `02DE28CD91A1A5C1A6B2AF81442C61864BB93489CD9205B8820867CAA30DA588` (FileVersion `1.0.1.0`) и `NBTUtil.exe` 152 064 B sha256 `A5AE0CA74888278F03612F649A2568C3593BE837BC9570803497FF72FB0BABE0`, рядом лежат транзитивные `NBTModel.dll` 61 440 B и `Substrate.dll` 351 232 B (`ProductVersion 1.3.9` — наша vendored-сборка, НЕ легаси 353 792 B / `1.3.11.0`); `NBTUtil.deps.json` фиксирует цепочку `NBTUtil → NBTModel → Substrate` (все `type: "project"`). Доказательства запуска (включая `--printtree`/`--json` на реальном `level.dat`) — `report.md` §4.
- Хеш-бейзлайн артефактов (чистые сборки `-m:1 -nr:false` после `IncludeSourceRevisionInInformationalVersion=false`, HEAD `e5b7dfe`; `-t:Rebuild` даёт те же значения; полная таблица — `report.md` §5): `Substrate\bin\Debug\net8.0\Substrate.dll` 397 312 B sha256 `A68D73B9E46B785948B88498E67C594E5A8ACFF6A96B1D9BA2D682ABBD887A78`; `Substrate\bin\Release\net8.0\Substrate.dll` 351 232 B sha256 `D0DD0F5EDACB05CB38509E3182764937451BD7A8E7FFC45E1E478F3C893E80EA`; `NBTModel\bin\Debug\net8.0\NBTModel.dll` 70 144 B sha256 `D7F41CFC592E5BE57574CB432E8E5D37483F1FF8BDD2CB57FDC9AB11CC0C6FCE`; `NBTModel\bin\Release\net8.0\NBTModel.dll` 61 440 B sha256 `A6CEF88FFDDE81CEEF5EAFFFB2764FB9B14BFCCBFCD3121D3E0FCF4D61ABBBA3`; android-флейвы (`bin\Debug\net8.0-android`, `bin\Release\net8.0-android`, по 70 144 B и 61 440 B) — sha256 контрольные, не воспроизводимые между чистыми сборками (`report.md` §6): `8F6EF3CD…` (Debug) и `660E1808…` (Release).
- Автотесты (`Tests/`) и фикстуры: прогон `.\Tests\run.ps1` → `TOTAL: passed=35 failed=0 skipped=1` (36 тестов: 5 целостность фикстур, 10 round-trip, 12 дифференциал порт vs легаси-бинарь, 9 region; 1 `KNOWN` — легаси-несоответствие `RegionFileDataNode.RegionCoordinates`), код возврата 0. Артефакт: `Tests\NBTModel.Tests\bin\Release\net8.0\NBTModelTests.dll` 86 528 B sha256 `44E6FE654FD988EEA5364ADBAB62E3C14A8FAE688646304933546C4FE20387A1`, `NBTModelTests.exe` 151 552 B sha256 `C557595D5CC4E9828735DEAD313A964F7EEE2C4B1B801ED0044133D43528040D`. Фикстуры: `Tests\Fixtures\Substrate.Tests\**` — 25 файлов, 174 645 B (upstream `minecraft-dotnet/Substrate`, MIT, коммит `d8438bc3bc2540ad0551a48bd710b58ba2ebe375`, каталог `Substrate.Tests/Data`), манифест `Tests\Fixtures\FIXTURES.md` (путь | размер | sha256) сверяется до прогона; ключевые факты: `1_8_3-survival/level.dat` 1 140 B sha256 `4858C101…`, `1_7_10-survival/region/r.0.0.mca` 151 552 B sha256 `0B26A4BD…` (35 чанков, timestamps `1428128187`, `Level` из 12 тегов). Не покрыто (S4b): cubic, schematic, поиск/замена, фильтры, clipboard, tag-mapping.
- Параметры Android-продукта (зафиксированы): `applicationId = ru.specter.nbtexplorerapk`, `minSdkVersion = 21`, `targetSdkVersion = 34` (сборка на API 34 из `.tools\android-sdk`), label = `NBTExplorer` (легаси `CFBundleIdentifier = jaquadro.nbtexplorer` не переносится) — `report.md` §3.
- Поисковый механизм общий для desktop и Android: `NBTModel/Search/SearchWorker.cs` (`ISearchState`, `NameValueSearchState`, `SearchWorker` — `public`, namespace `NBTExplorer`, TFM-независимый); легаси-копия `NBTExplorer/SearchWorker.cs` удалена из кода и из csproj.
- `NBTModel` не содержит WinForms/GDI/P-Invoke: платформенные зависимости вынесены в делегаты `NBTModel.Interop.FormRegistry` и интерфейс `INbtClipboardController` — модель переносится на Android без правок UI-кода.
- Единственные условные компиляции в модели — 4 файла: `TagByteArrayDataNode.cs`, `TagIntArrayDataNode.cs`, `TagShortArrayDataNode.cs`, `TagLongArrayDataNode.cs`: `#if WINDOWS || ANDROID` в `CanEditNode` (hex-редактор массивов тегов есть и на десктопе, и на Android). `WINDOWS` определяется в самом `NBTModel.csproj` только для не-android flavor'ов, `ANDROID` для `net8.0-android` определяет workload (проверено компиляционным зондом).
- Substrate использует `System.Drawing` ровно в одном файле — `Substrate/Source/Data/MapConverter.cs` (карты мира → bitmap). Он исключён из `net8.0`-сборки `Substrate/Substrate.csproj`; остальной кластер `Substrate.Data.Map*` компилируется и присутствует в dll. `NBTModel`/`NBTUtil` `Substrate.Data` не используют (состав и исключения — `report.md` §2).

## Root allowlist

В корне репозитория разрешены только:

- `AGENTS.md`, `README.md`, `LICENSE.txt`, `.gitignore`, `.gitattributes`, `NBTExplorer.sln`, `global.json`, `Directory.Build.props`
- директории кода: `NBTExplorer/`, `NBTModel/`, `NBTUtil/`, `Substrate/`, `NBTExplorer.Android/`, `Tests/`, `scripts/`
- `References/` (легаси-бинарь Substrate), `NBTExplorer.Installer/` (WiX, только Windows), `examples/` (референсные документы, read-only)
- gitignored рабочие области: `bin/`, `obj/`, `dist/` (готовые APK: `dist/apk/*.apk`), `.tools/` (локальный `DOTNET_ROOT` в `.tools/dotnet8`, приватный Android SDK в `.tools/android-sdk`, AVD в `.tools/avd` + `.tools/keystores`), `.tmp/` (в т.ч. `tests-work` для прогонов тестов, `home` для домашний каталогов эмулятора), `.android-build/`, `Staging/`, `UpgradeLog*.htm`

Временные скрипты (`tmp-*.ps1`, `tmp-*.mjs`, `tmp-*.cs`) удалять после использования. `examples/` и чужие референс-артефакты не коммитить в состав сборки (в git они не участвуют).
