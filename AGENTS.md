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
| `NBTExplorer/NBTExplorer.csproj` | `net8.0-windows` | WinForms-десктоп (референс UI и поведение): SDK-style, `WinExe`, `UseWindowsForms=true`, `GenerateAssemblyInfo=false` → `2.8.0.0` из легаси `Properties/AssemblyInfo.cs`; `ProjectReference` на `NBTModel` + `Substrate` (вместо `HintPath` на `References/Substrate.dll`), `PackageReference System.Configuration.ConfigurationManager 8.0.0` (для `ApplicationSettingsBase`); `EnableUnsafeBinaryFormatterSerialization=true` (легаси `imageList*.ImageStream`/`_nodeTree.SelectedNodes` в .resx). Из компиляции ИСКЛЮЧЕНО: `Mac\**\*.cs`, `ProgramMac.cs` (оба MonoMac; `ProgramMac.cs` лежит в корне проекта), вендорский `Vendor\Be.Windows.Forms.HexBox\AssemblyInfo.cs`; `LogicalName` для `Vendor\Be.Windows.Forms.HexBox\Properties\Resources.resx` → `Be.Windows.Forms.Properties.Resources.resources`. Точечные `NoWarn` в csproj: `MSB3825;SYSLIB0003;CS0108` (§1/§6) |
| `NBTExplorer.Android/` | `net8.0-android` | Android-приложение: SDK-style (`RootNamespace`/`AssemblyName` = `NBTExplorer.Android`, без дефисов — §6), единственная зависимость — `ProjectReference` на `NBTModel`, **никаких `PackageReference`** (только фреймворковые `Mono.Android`/`Android.Widget`, БЕЗ AndroidX — NuGet внутри задач недоступен, §3). Состав фаз S6+S7: `NBTExplorer.Android.csproj`, `Properties\AndroidManifest.xml`, `MainActivity.cs` (один `ListView` в двух режимах — браузер файлов ↔ дерево тегов; кнопки `Up`/`Files`/`Tree`/`Storage access`; `OnBackPressed` дерево→браузер→родительский каталог; отладочные extras `nbte-open` и `nbte-tree`), `FileBrowser.cs` (`System.IO`-перечисление + `BaseAdapter` с иконками `tree_10_folder`/`tree_12_wooden_box`/`tree_15_question_white`), `NbtTreeAdapter.cs` (плоский список видимых узлов: обход по `DataNode.IsExpanded`, отступ `Depth*16 dp`, маркеры `+ `/`- `, иконки по точному типу узла — перенос реестра `NodeTreeController.cs:744-768`), `NbtDocumentOpener.cs` (`FileTypeRegistry.RegisteredTypes` → резерв `NbtFileDataNode.TryCreateFrom`, `DirectoryDataNode`, `ResolveTagsRoot`, печать `NBTE-FAIL` на всех ветках отказа), `NbtProbeLog.cs` (`NBTE-OPEN`/`NBTE-REGION`/`NBTE-LIST`/`NBTE-FAIL`/`NBTE-EXPAND`/`NBTE-COLLAPSE`/`NBTE-TREE`), `Resources\values\strings.xml`, `Resources\drawable\**` (41 PNG). Project-scoped `NoWarn CA1422`. Не реализовано: диалоги редактирования/создания/удаления/rename тегов, hex-редактор, поиск/замена, контекстные меню, сохранение состояния дерева между запусками |
| `Tests/` | `net8.0` | автотесты модели + фикстуры: `Tests\NBTModel.Tests` — SDK-style, `OutputType=Exe`, `AssemblyName=NBTModelTests`, собственный мини-раннер (`Harness.cs`/`Program.cs`), **без NuGet/`PackageReference`**, только `ProjectReference` на `NBTModel`; фикстуры `Tests\Fixtures\Substrate.Tests\**` (25 файлов, 174 645 B) + манифест sha256 `Tests\Fixtures\FIXTURES.md`; обёртка `Tests\run.ps1`. Покрыто (S4a + S4b, 92 теста): ядро — round-trip NBT-файлов, дифференциальная сверка с легаси-бинарём (20 файлов), region `.mca` (чтение + удаление чанка); дополнительно — cubic-region (включая побайтовые доказательства бага 256-vs-4096), несжатые файлы/`idcounts.dat`/`*.schematic`, `SearchWorker`, `SearchRule`-иерархия и парсеры фильтров, `NbtClipboardData`/copy-paste-cut-delete-rename через делегаты. Не покрыто: только `Substrate.Nbt.SchemaNode*`/`SchemaOptions` (tag-mapping) — модель их не использует. **В `NBTExplorer.sln` добавлен** (фаза S5, solution-папка `Tests`) — собирается общей командой сборки solution, прогон по-прежнему `.\Tests\run.ps1` |

Легаси, исключаемое из сборки (файлы остаются в репозитории): `NBTExplorer/NBTExplorerMac.csproj` и `NBTExplorer/Mac/**` + `NBTExplorer/ProgramMac.cs` (MonoMac, не переносится — исключены `<Compile Remove>` в `NBTExplorer.csproj`), `NBTExplorer.Installer/**` (WiX, только Windows; с фазы S5 **удалён из `NBTExplorer.sln`**, так как `.wixproj` не имеет restore-цели → `NU1503`), `References/Substrate.dll` (ориентир API и эталон ИСПОЛНЕНИЯ для дифференциальных тестов wire-формата; **ни один собираемый проект на него не ссылается** — легаси-`<Reference>`/`HintPath` в `NBTExplorer/NBTExplorer.csproj` удалён на фазе S5, §2).

## Команды сборки

Инструментарий лежит в workspace (`.tools\dotnet8` — .NET SDK 8.0.428 с workload `android`, `.tools\android-sdk` — platform API 34 + build-tools 34.0.0). Любая сборка начинается с инициализации окружения; **MSBuild всегда однопоточно** (`-m:1 -nr:false`), иначе в DSH-песочнице сборка падает без текста ошибки.

```powershell
. .\scripts\env.ps1            # DOTNET_ROOT, ANDROID_HOME, JAVA_HOME, NuGet/TEMP в workspace

# Восстановление/сборка всей системы проектов
dotnet build NBTExplorer.sln -c Release -m:1 -nr:false

# Только Android APK (сборка без укладки)
dotnet build NBTExplorer.Android/NBTExplorer.Android.csproj -c Release -m:1 -nr:false

# Подписанный релизный APK (свойства подписи подтверждены по Xamarin.Android.Common.targets:2364-2375)
# ВНИМАНИЕ: выходной файл называется по $(AndroidPackage) = ApplicationId, то есть
# `ru.specter.nbtexplorerapk-Signed.apk`, а НЕ `NBTExplorer.Android-Signed.apk` (report.md §6)
# ОБЯЗАТЕЛЬНО удалить bin и obj проекта: инкрементальный `publish` НЕ переподписывает APK
# (цель `_Sign` считает себя актуальной — кэш `obj\Release\net8.0-android\build.props` не содержит
# свойств подписи), и в артефакт тихо попадает прежний debug-сертификат (report.md §6)
Remove-Item NBTExplorer.Android\bin,NBTExplorer.Android\obj -Recurse -Force -ErrorAction SilentlyContinue
dotnet publish NBTExplorer.Android\NBTExplorer.Android.csproj -c Release -f net8.0-android -m:1 -nr:false `
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=<ws>\.tools\keystores\nbtexplorer.keystore `
  -p:AndroidSigningStorePass=android -p:AndroidSigningKeyAlias=nbtexplorer -p:AndroidSigningKeyPass=android
Copy-Item NBTExplorer.Android\bin\Release\net8.0-android\publish\ru.specter.nbtexplorerapk-Signed.apk `
  dist\apk\NBTExplorer-1.1.0-release.apk -Force

# Контроль подписи по СЕРТИФИКАТУ, а не по имени/размеру: на нашем keystore выходит
# CN=NBTExplorer, OU=Android, O=NBTExplorer-apk, C=US (debug-ключ SDK — CN=Android Debug)
& "$env:ANDROID_HOME\build-tools\34.0.0\apksigner.bat" verify --print-certs dist\apk\NBTExplorer-1.1.0-release.apk

# Быстрая итерация установки на x86_64-AVD: ОБЯЗАТЕЛЬНО Release (одно ABI, без AOT) —
# Debug-`publish` даёт APK БЕЗ управляемых сборок приложения (quick-deploy,
# EmbedAssembliesIntoApk=false): adb install проходит, но кода в APK нет (report.md §6).
# Только для .tmp (в dist не класть); форма `-p:RuntimeIdentifiers=` (множественное число)
# ломает restore графа → NU1301 (report.md §6)
dotnet publish NBTExplorer.Android\NBTExplorer.Android.csproj -c Release -f net8.0-android -m:1 -nr:false `
  -p:RuntimeIdentifier=android-x64 -p:RunAOTCompilation=false `
  -p:AndroidKeyStore=true -p:AndroidSigningKeyStore=<ws>\.tools\keystores\nbtexplorer.keystore `
  -p:AndroidSigningStorePass=android -p:AndroidSigningKeyAlias=nbtexplorer -p:AndroidSigningKeyPass=android `
  -o .tmp\apk-s7-relx64
# состав кода в быстрой укладке (должны быть NBTExplorer.Android, NBTModel, Substrate):
# python -c "import zipfile; z=zipfile.ZipFile(r'.tmp\apk-s7-relx64\ru.specter.nbtexplorerapk-Signed.apk'); print(z.read('assemblies/assemblies.manifest').decode())"

# Проверка параметров APK
& "$env:ANDROID_HOME\build-tools\34.0.0\aapt.exe" dump badging dist\apk\NBTExplorer-1.1.0-release.apk

# Установка и запуск на AVD `nbte` (эмулятор поднимает ТОЛЬКО координатор — report.md §6)
# Смена сертификата (debug ↔ наш keystore) требует `adb uninstall` перед install,
# иначе `INSTALL_FAILED_UPDATE_INCOMPATIBLE`; после uninstall заново давать appops (report.md §6)
& "$env:ANDROID_HOME\platform-tools\adb.exe" -s emulator-5554 install -r dist\apk\NBTExplorer-1.1.0-release.apk
& "$env:ANDROID_HOME\platform-tools\adb.exe" -s emulator-5554 shell appops set ru.specter.nbtexplorerapk MANAGE_EXTERNAL_STORAGE allow
& "$env:ANDROID_HOME\platform-tools\adb.exe" -s emulator-5554 shell am start -n ru.specter.nbtexplorerapk/ru.specter.nbtexplorerapk.MainActivity --es nbte-open /sdcard/Download/NBTExplorerTest/level.dat
& "$env:ANDROID_HOME\platform-tools\adb.exe" -s emulator-5554 logcat -d -s NBTExplorer

# Headless-зонды верификации (вне solution, собираются отдельно; пути — от корня репозитория)
dotnet build scripts\verify\s7probe\s7probe.csproj -c Release -m:1 -nr:false
.\scripts\verify\s7probe\bin\Release\net8.0\s7probe.exe      # expects для NBTE-TREE/EXPAND/FAIL без устройства
dotnet build scripts\verify\s5probe\S5Probe.csproj -c Release -m:1 -nr:false
.\scripts\verify\s5probe\bin\Release\net8.0-windows\S5Probe.exe   # БЕЗ аргументов: состав desktop-сборки + .resx
dotnet build scripts\verify\xcheck\xcheck.csproj -c Release -m:1 -nr:false
.\scripts\verify\xcheck\bin\Release\net8.0\xcheck.exe        # дифференциал wire-формата с легаси-бинарём
dotnet build scripts\verify\canedit\canedit.csproj -c Release -m:1 -nr:false
.\scripts\verify\canedit\bin\Release\net8.0\canedit.exe NBTModel\bin\Debug\net8.0\NBTModel.dll Substrate\bin\Debug\net8.0\Substrate.dll
.\scripts\verify\canedit\bin\Release\net8.0\canedit.exe NBTModel\bin\Debug\net8.0-android\NBTModel.dll Substrate\bin\Debug\net8.0\Substrate.dll
dotnet build scripts\verify\rprobe\rprobe.csproj -c Release -m:1 -nr:false
.\scripts\verify\rprobe\bin\Release\net8.0\rprobe.exe        # воспроизводство легаси-бага cubic (256 vs 4096)
dotnet build scripts\verify\apidiff\apidiff.csproj -c Release -m:1 -nr:false
.\scripts\verify\apidiff\bin\Release\net8.0\apidiff.exe References\Substrate.dll Substrate\bin\Release\net8.0\Substrate.dll

# Извлечение иконок дерева/правил из легаси imageList1 (активы уже в репозитории; пересоздавать только при смене иконок)
dotnet build scripts\verify\IconExtract\IconExtract.csproj -c Release -m:1 -nr:false
.\scripts\verify\IconExtract\bin\Release\net8.0-windows\IconExtract.exe Release

# Автотесты модели (свой мини-раннер, без NuGet и без `dotnet test`)
.\Tests\run.ps1                     # сборка + полный прогон; exit code = код прогона
.\Tests\run.ps1 -Filter Region      # только RegionFileTests
.\Tests\run.ps1 -List               # список тестов
.\Tests\run.ps1 -SkipBuild          # прогон без пересборки
```

Сборка solution целиком **успешна**: `dotnet build NBTExplorer.sln -c Release -m:1 -nr:false` → `Build succeeded. 0 Warning(s) 0 Error(s)`, exit 0 (и `-c Debug` — то же). В solution входят 6 проектов: `NBTExplorer` (net8.0-windows), `NBTModel` (net8.0;net8.0-android), `NBTUtil` (net8.0), `Substrate` (net8.0), `Tests\NBTModel.Tests` (net8.0), `NBTExplorer.Android` (net8.0-android — добавлен фазой S6 командой `dotnet sln NBTExplorer.sln add NBTExplorer.Android\NBTExplorer.Android.csproj`). Флаги `-m:1 -nr:false` применимы только к `build/restore/msbuild/publish` — у `dotnet sln add/remove/list` их быть не должно (иначе флаги уходят в параметр проекта, §6). Исторические падения легаси (`MSB3644` нет reference-сборок net2.0; `NU1503` у WiX-`.wixproj` без restore-цели) устранены фазой S5: десктоп переведён на SDK-style, `NBTExplorer.Installer.wixproj` из solution удалён — описаны как PITFALL в `report.md` §6, не как текущее состояние.

Готовые APK-артефакты складывать в `dist\apk\` (gitignored) с версией в имени файла; текущий релизный артефакт — `dist\apk\NBTExplorer-1.1.0-release.apk` (собирается подписанным командой `publish` выше; sha256 android-артефактов не воспроизводим между сборками — сверять размер + `aapt dump badging`, `report.md` §5/§6).

## Environment (this machine)

- Shell: `pwsh` = PowerShell 7.6.9 portable (`C:\Users\USER\.dsh\tools\pwsh7`), персистентно в user PATH. `powershell.exe` 5.1 не использовать (ACP-дефолты файлов, ломает вложенные кавычки).
- Рабочий .NET: `.tools\dotnet8` — SDK `8.0.428` с установленным workload `android` (манифест `34.0.154/8.0.100`). Системный `C:\Program Files\dotnet` (SDK `8.0.428`, `10.0.404`) для Android-сборки непригоден: workload туда поставить нельзя, `global.json` закрепляет band 8.
- Рабочий Android SDK: `.tools\android-sdk` (`platforms\android-34`, `build-tools\34.0.0`, `platform-tools\`). Системный `C:\Users\USER\AppData\Local\Android\Sdk` содержит `build-tools` 35/36/36.1/37, `platforms` android-35/36/36.1, `emulator`, `ndk`, `system-images`, но **не доступен на запись** из агента — использовать только для emulator/AVD и чтения.
- JDK: для Android-сборки `C:\Program Files\Java\jdk-17` (ставится в `JAVA_HOME` через `scripts/env.ps1`); `java` в PATH — JDK 27, для Android-тулзов не использовать.
- AVD: рабочий — `nbte` внутри workspace (`ANDROID_AVD_HOME = <ws>\.tools\avd`, есть `<ws>\.tools\avd\nbte.ini` и `nbte.avd`), создаётся/запускается скриптом `scripts\emulator.ps1` (`-Create`, запуск без параметров = headless с логом `.tmp\emulator.log`, `-Probe`, `-Stage`, `-Kill`, `-Wipe` — без `-Wipe` повторный запуск сохраняет `/data` и `/sdcard`, `-Repair` — убивает процессы `qemu-system*`/`emulator` и сносит `*.qcow2`+лока AVD, если гость завис в `offline` после гибели job'а (report.md §6)); бинари `emulator.exe`/`adb.exe`/`avdmanager.bat` берутся из системного SDK (только чтение), домашние каталоги пересаются в `<ws>\.tmp\home`. `%USERPROFILE%\.android\avd` (в т.ч. чужой `ExpoAVD`) для агента недоступен на запись — не использовать. `adb` (TCP 5037) внутри песочницы работает; подтверждение смоук-среды — `report.md` §5. **Эмулятор поднимает и удерживает ТОЛЬКО координатор** (управляемый фоновый job: гость умирает вместе с деревом процесса job'а, §6 `report.md`); субагенту запуск `scripts\emulator.ps1`/`emulator.exe`/`avdmanager` запрещён.
- Git 2.46: сетевые операции (`clone/fetch/ls-remote`) в песочнице падают (`sh.exe: couldn't create signal pipe, Win32 error 5`). Локальные `status/log/commit` работают. Загрузка внешних источников — `node` fetch + `tar`.
- Сеть: `node`/`python`/`dotnet` (NuGet) ходят в HTTPS из песочницы нормально; `curl.exe`/`Invoke-WebRequest` (Schannel) — `SEC_E_NO_CREDENTIALS`. `NU1301` у `dotnet restore` означает не сеть, а запрет на запись кэша в `%LOCALAPPDATA%\NuGet` — лечить `NUGET_PACKAGES` + `NUGET_HTTP_CACHE_PATH` в workspace.
- DSH file sandbox: `workspace-write`, и **запись вне workspace запрещена даже с `sandbox_permissions: danger-full-access`** (это границы ОС-ACL/песочницы, а не approvals). Все инструменты, кэши, NuGet, TEMP, keystore — только внутри `E:\dev\C#\NBTExplorer-apk`.
- Node v24 и Python 3.11 в PATH. Node ≥ 19 не запускает `.cmd`-шимы без shell — вызывать `node.exe`/`npm.cmd` напрямую либо обходить через прямые вызовы.
- Диск: `E:` ~134 ГБ свободно, `C:` ~80 ГБ. Тулчейн-артефакты (`.tools/`, `dist/`, `bin/`, `obj/`, `.tmp/`) держать внутри workspace и в `.gitignore`.

## Ground truth (this project)

- Upstream-форк: `jaquadro/NBTExplorer` (MIT, ветка `master`, HEAD upstream `15b1b28` = HEAD нашей ветки на момент старта).
- Легаси-бинарь NBT-библиотеки `References\Substrate.dll` (353 792 B): `BD27F3309530A1937B068E6B9F1B5663BF5E28E4619EF25724A3290EB491E765` — единственный нетекстовый бинарь в репозитории, целевой ориентир API (`Substrate.Nbt`, `Substrate.Core`).
- Исходники Substrate: `https://github.com/minecraft-dotnet/Substrate` (бывший `jaquadro/Substrate`), MIT, ветка `master`, layout `SubstrateCS/Source/**` + `SubstrateCS/Vendor/DotNetZip/Zlib/**`. Ссылка solution на отсутствующий `..\Substrate\SubstrateCS\Substrate (NET2).csproj` (GUID `{AFE30E14-3F2F-4461-9F7D-147AB4DCA4C3}`) из `NBTExplorer.sln` удалена; вместо неё в solution подключён `Substrate\Substrate.csproj`.
- Проекты: `NBTModel` — SDK-style, `net8.0;net8.0-android`, `RootNamespace=NBTExplorer.Model`, сборка `NBTModel.dll` `1.1.0.0` (`net8.0`-flavor с `WINDOWS`, `net8.0-android`-flavor с авто-`ANDROID`); `Substrate` — SDK-style `net8.0`; `NBTUtil` — SDK-style `net8.0` (`OutputType=Exe`, `GenerateAssemblyInfo=false` → сборка `NBTUtil.dll` `1.0.1.0` из легаси `Properties/AssemblyInfo.cs`), единственный reference — `ProjectReference` на `NBTModel` (Substrate транзитивен, `ProjectReference`/`<Reference>` на Substrate в `NBTUtil` нет), легаси `App.config` в csproj не подключён. `NBTExplorer` — SDK-style `net8.0-windows` (WinExe, `UseWindowsForms=true`, `GenerateAssemblyInfo=false` → `AssemblyVersion=AssemblyFileVersion=2.8.0.0` из легаси `Properties/AssemblyInfo.cs`), ссылки — `ProjectReference` на `NBTModel` и `Substrate` + `PackageReference System.Configuration.ConfigurationManager 8.0.0`; из компиляции исключены `Mac\**\*.cs`, `ProgramMac.cs` и вендорский `Vendor\Be.Windows.Forms.HexBox\AssemblyInfo.cs`; `EnableUnsafeBinaryFormatterSerialization=true` (+ project-scoped `NoWarn MSB3825;SYSLIB0003;CS0108`). Не собирается и вне solution: `NBTExplorer.Installer` (WiX, `.wixproj`), `NBTExplorer/NBTExplorerMac.csproj` (MonoMac).
- Артефакты `NBTUtil` (чистые сборки `-m:1 -nr:false`, git-revision в версию не встраивается): `NBTUtil\bin\Release\net8.0\NBTUtil.dll` 31 232 B sha256 `FA82F9E26C66DDD13647BD7B5CABC6BA72208613DB536A3E6DB119BC4ABBF7B4` (FileVersion `1.0.1.0`) и `NBTUtil.exe` 152 064 B sha256 `A5AE0CA74888278F03612F649A2568C3593BE837BC9570803497FF72FB0BABE0`, рядом лежат транзитивные `NBTModel.dll` 61 440 B и `Substrate.dll` 351 232 B (`ProductVersion 1.3.9` — наша vendored-сборка, НЕ легаси 353 792 B / `1.3.11.0`); `NBTUtil.deps.json` фиксирует цепочку `NBTUtil → NBTModel → Substrate` (все `type: "project"`). Доказательства запуска (включая `--printtree`/`--json` на реальном `level.dat`) — `report.md` §4.
- Артефакты WinForms-десктопа (фаза S5, чистая сборка `-m:1 -nr:false`, solution-конфиг `Release|Any CPU`): `NBTExplorer\bin\Release\net8.0-windows\NBTExplorer.exe` 253 952 B sha256 `A27DEA58613AAEBC153B6E192CC696E8C5398F3062806E029614C73D9B3DE8D2` (apphost) и `NBTExplorer.dll` 418 304 B sha256 `A9D29C5347BEE496CDFDD659A4922B3AE0DEEA773986896DF1DFD2F5107BA94C`; `FileVersion = ProductVersion = 2.8.0.0` (легаси-значение из `Properties/AssemblyInfo.cs`, не менялось), `ProductName = NBTExplorer`; в том же каталоге `NBTExplorer.runtimeconfig.json` 458 B с `System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization: true` (обязателен: легаси `imageList1.ImageStream`/`_nodeTree.SelectedNodes` в .resx — BinaryFormatter), `NBTExplorer.dll.config` 268 B (легаси `app.config`, CoreCLR не читает), транзитивные `NBTModel.dll` 61 440 B и `Substrate.dll` 351 232 B (1.3.9.0). Состав `NBTExplorer.sln` после S5: `NBTExplorer`, `NBTModel`, `NBTUtil`, `Substrate`, `Tests\NBTModel.Tests` — WiX `NBTExplorer.Installer.wixproj` из solution удалён. Headless-доказательства по десктопу (рефлекторный зонд `scripts\verify\s5probe`: 73 типа, `GetTypes()` без `ReflectionTypeLoadException`, `Substrate 1.3.9.0` в `GetReferencedAssemblies()`, `ImageList.Images.Count = 18` у MainForm / 22 у FindReplace) — `report.md` §4.
- Хеш-бейзлайн артефактов (полная чистая сборка solution: перед сборкой удалены `bin` и `obj` всех проектов, `dotnet build NBTExplorer.sln -c <cfg> -m:1 -nr:false` → `0 Warning(s) / 0 Error(s)`; в `Directory.Build.props` включены `IncludeSourceRevisionInInformationalVersion=false` + `EnableSourceLink=false` + `DeterministicSourcePaths=false`, поэтому хеши не зависят от коммита — проверка: пересъёмка на HEAD `2a9b78f` дала те же значения, что на HEAD `db59c7d` (11 из 11), третья пересъёмка на HEAD `aa2fbb9` — те же значения по всем артефактам, кроме изменившегося кодом тестов `NBTModelTests.dll`; полная таблица — `report.md` §5). Release: `Substrate\bin\Release\net8.0\Substrate.dll` 351 232 B `E4DD2AF9B3A3708525F4117CF1D6F42D95199350E5306A42837C48EB1EE600AF` (+ `.pdb` 170 100 B `AD5DA4749D1A45EB765A08048212BC1EB01EA2F3E3C276B3609A19844AA8BF98`); `NBTModel\bin\Release\net8.0\NBTModel.dll` 61 440 B `21000CFF9CC47FFF5EBFE815BB2BD78D96041A5B953036C97A3F5D3CF06E6DB7`; `NBTUtil\bin\Release\net8.0\NBTUtil.dll` 31 232 B `FA82F9E26C66DDD13647BD7B5CABC6BA72208613DB536A3E6DB119BC4ABBF7B4`; `NBTExplorer\bin\Release\net8.0-windows\NBTExplorer.dll` 418 304 B `A9D29C5347BEE496CDFDD659A4922B3AE0DEEA773986896DF1DFD2F5107BA94C`; `Tests\NBTModel.Tests\bin\Release\net8.0\NBTModelTests.dll` 201 728 B `BB3FB4E47E2C70B43BACAE1D5A4F53497BA085FDC7E9118B4169C1599F7CEA57`; apphost-`exe` (`NBTUtil.exe` 152 064 B `A5AE0CA7…`, `NBTExplorer.exe` 253 952 B `A27DEA58…`, `NBTModelTests.exe` 151 552 B `C557595D…`) идентичны в Debug и Release. Debug: `Substrate.dll` 397 312 B `CAC0A0DBD50C757D615CFDC3DB236C514891B3B77F58706A4ABA7E0241E35DFB`; `NBTModel.dll` (net8.0) 70 144 B `864576593969BC123A5E017F82FB3654E21941798FBA01C189CD35BCDE0F1A59`; `NBTUtil.dll` 34 304 B `FDA35A5BFBCA5BB9DDF121DFA4FFD369DE957573981728702326B8D4A1C0BC94`; `NBTExplorer.dll` 438 272 B `D159B210F907B01805F738022F4257F8F85A7529BABC57CB4408C2C221F9A2D3`; `NBTModelTests.dll` 206 848 B `917B7134DCA03D24DC48D91ABFDD760ACDFF02533E3E20ADEAA4DF88E714E9B6`. `net8.0-android`-`NBTModel.dll` (70 144 B Debug / 61 440 B Release) — sha256 **контрольный**, меняется между чистыми сборками одного кода (Release `A1A1AD69…` → `B7902364…` → `D0B6984F…`, Debug `421A80B0…` → `810EF022…`) — сверять размер + API/IL (§6).
- Автотесты (`Tests/`) и фикстуры: прогон `.\Tests\run.ps1` → `RUN: 92 of 92 tests`, `TOTAL: passed=87 failed=0 skipped=5`, код возврата 0 (проверено дважды — значения идентичны). Состав: S4a — `FixtureIntegrityTests` 5, `NbtFileRoundTripTests` 10, `DifferentialLegacyTests` 12, `RegionFileTests` 9; S4b — `CubicRegionTests` 8, `UncompressedAndSchematicTests` 9, `SearchWorkerTests` 13, `SearchRulesAndFilterTests` 13, `ClipboardRoundTripTests` 13. Пять `[KnownIssue]` (легаси-несоответствия, production-код не правится): `RegionFileTests.RegionCoordinatesDoesNotAcceptFullPath`, `CubicRegionTests.ReopenMustSeeExactlyTheWrittenChunks` (cubic 256 vs 4096), `CubicRegionTests.CubicChunkDeleteIsNotSupportedCleanly` (`RegionParent == null` → NRE), `ClipboardRoundTripTests.ListContainerMutationMustMarkNodeModified` (`ListTagContainer._modifyHandler`), `SearchRulesAndFilterTests.ConverterMustHandleEqualPrecedenceChain` (бесконечный цикл shunting-yard; защищён `Task.Run(…).Wait(400)`). Прогоны по группам (`-Filter`, exit 0): CubicRegion 8 → 6/0/2, UncompressedAndSchematic 9 → 9/0/0, SearchWorker 13 → 13/0/0, SearchRulesAndFilter 13 → 12/0/1, Clipboard 13 → 12/0/1. Артефакт: `Tests\NBTModel.Tests\bin\Release\net8.0\NBTModelTests.dll` 201 728 B sha256 `BB3FB4E47E2C70B43BACAE1D5A4F53497BA085FDC7E9118B4169C1599F7CEA57`, `NBTModelTests.exe` 151 552 B sha256 `C557595D5CC4E9828735DEAD313A964F7EEE2C4B1B801ED0044133D43528040D`. Фикстуры: `Tests\Fixtures\Substrate.Tests\**` — 25 файлов, 174 645 B (upstream `minecraft-dotnet/Substrate`, MIT, коммит `d8438bc3bc2540ad0551a48bd710b58ba2ebe375`, каталог `Substrate.Tests/Data`), манифест `Tests\Fixtures\FIXTURES.md` (путь | размер | sha256) сверяется до прогона; ключевые факты: `1_8_3-survival/level.dat` 1 140 B sha256 `4858C101…`, `1_7_10-survival/region/r.0.0.mca` 151 552 B sha256 `0B26A4BD…` (35 чанков, timestamps `1428128187`, `Level` из 12 тегов). Не покрыто: только кластер `Substrate.Nbt.SchemaNode*`/`SchemaOptions` (tag-mapping) — `NBTModel` его не использует (работает с сырыми `TagNode`). Ловушки модели, найденные тестами, — `report.md` §6 «Pitfalls фазы S4b».
- Параметры Android-продукта (зафиксированы): `applicationId = ru.specter.nbtexplorerapk`, `minSdkVersion = 21`, `targetSdkVersion = 34` (сборка на API 34 из `.tools\android-sdk`), label = `NBTExplorer` (легаси `CFBundleIdentifier = jaquadro.nbtexplorer` не переносится) — `report.md` §3.
- Android-приложение `NBTExplorer.Android` (фазы S6+S7): SDK-style `net8.0-android`, `OutputType=Exe`, `RootNamespace` = `AssemblyName` = `NBTExplorer.Android`, `SupportedOSPlatformVersion=21`, `ApplicationId=ru.specter.nbtexplorerapk`, `ApplicationDisplayVersion=1.1.0`, `ApplicationVersion=110`, `AndroidPackageFormat=apk`, `AndroidManifest=Properties\AndroidManifest.xml`, project-scoped `NoWarn CA1422`; единственный reference — `ProjectReference` на `NBTModel`, `PackageReference` нет (только фреймворковые `Android.Widget`, без AndroidX — §3). Релизный подписанный артефакт: `dist\apk\NBTExplorer-1.1.0-release.apk` 15 078 420 B sha256 `AF67E2A37B5FCF3C3963801CE014F6F1559F537C210654588788268FB35B7627` (**контрольный**: android-хеши не воспроизводимы, §6; собирать ТОЛЬКО после удаления `NBTExplorer.Android\bin` и `obj` — иначе инкрементальный `publish` тихо оставляет debug-подпись, §6), байтово идентичен `NBTExplorer.Android\bin\Release\net8.0-android\publish\ru.specter.nbtexplorerapk-Signed.apk`. Подпись подтверждена сертификатом, а не именем файла: `apksigner verify --print-certs` → `CN=NBTExplorer, OU=Android, O=NBTExplorer-apk, C=US`, digest `4c7c6e0677fcafa4915745276b55a0cb49617b1cc626203bfd3a57ff54fc9dca` (keystore `.tools\keystores\nbtexplorer.keystore` 2 706 B, alias `nbtexplorer`, store/key password `android`; debug-keystore SDK даёт другой сертификат `CN=Android Debug` / `d3ab6df0…`, §6). `aapt dump badging` → `package: name='ru.specter.nbtexplorerapk' versionCode='110' versionName='1.1.0' compileSdkVersion='34'`, `sdkVersion:'21'`, `targetSdkVersion:'34'`, `application-label:'NBTExplorer'`, `launchable-activity: name='ru.specter.nbtexplorerapk.MainActivity'`, `uses-permission` WRITE(max29)/READ(max32)/MANAGE_EXTERNAL_STORAGE, `native-code: 'arm64-v8a' 'armeabi-v7a' 'x86' 'x86_64'`. **Именно этот APK установлен и проверен на AVD `nbte`** (`adb -s emulator-5554`; `adb install -r` поверх прежней нашей подписи → `Success`, право `appops … MANAGE_EXTERNAL_STORAGE allow` сохраняется): холодный старт — ровно одна строка `NBTE-LIST /sdcard/Download/NBTExplorerTest dirs=1 files=1`; `--es nbte-open …/level.dat` → `NBTE-OPEN … node=NbtFileDataNode rootChildren=36` + сводка на экране; `--es nbte-tree …/level.dat` → `NBTE-TREE … visible=38 expanded=2 maxDepth=2`; `--es nbte-tree …/region/r.0.0.mca` → `NBTE-REGION … chunks=35` + `NBTE-TREE … visible=71 expanded=36 maxDepth=2`; тап по файлу в браузере переключает список на дерево, тап по строке `GameRules` → `NBTE-EXPAND /level.dat/Data/GameRules children=15` + `NBTE-TREE … visible=53 expanded=3 maxDepth=3`, повторный тап → `NBTE-COLLAPSE` + возврат `38/2/2`; кнопка `Files` → `NBTE-LIST`; мусорный `bogus.dat` → `NBTE-FAIL /sdcard/Download/NBTExplorerTest/bogus.dat error=no NBT reader for this file` (в фазе S6 этот лог не печатался — исправлено); `FATAL EXCEPTION` — 0; снимки `.tmp\s7-dist-tree.png` 243 069 B, `.tmp\s7-dist-region.png` 267 044 B, `.tmp\s7-tree-{level,region,expanded}.png`. Быстрая одно-ABI укладка для итераций: `.tmp\apk-s7-relx64\ru.specter.nbtexplorerapk-Signed.apk` 3 478 106 B, Release + `android-x64` + без AOT + наш keystore (Debug-публикация НЕ пригодна: в APK нет managed-сборок, §6). Эталонные числа дерева — headless-зонд `scripts\verify\s7probe` (§5, §6). Не реализовано: диалоги редактирования, поиск/замена, hex, сохранение состояния дерева (S8+). Состав `NBTExplorer.sln` — 6 проектов. Детали (структура проекта, манифест, extras, форматы logcat-строк, семантика `rootChildren`, карта иконок) — `report.md` §3/§4/§5.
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
