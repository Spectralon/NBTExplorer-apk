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
| `Tests/` | `net8.0` | автотесты модели + фикстуры |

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

# Установка и запуск на устройстве / AVD ExpoAVD
& "$env:ANDROID_HOME\platform-tools\adb.exe" install -r dist\apk\NBTExplorer.apk
& "$env:ANDROID_HOME\platform-tools\adb.exe" logcat -d -s NBTExplorer

# Автотесты модели
dotnet test Tests/NBTModel.Tests/NBTModel.Tests.csproj -c Release -m:1 -nr:false
```

Готовые APK-артефакты складывать в `dist\apk\` (gitignored) с версией в имени файла.

## Environment (this machine)

- Shell: `pwsh` = PowerShell 7.6.9 portable (`C:\Users\USER\.dsh\tools\pwsh7`), персистентно в user PATH. `powershell.exe` 5.1 не использовать (ACP-дефолты файлов, ломает вложенные кавычки).
- Рабочий .NET: `.tools\dotnet8` — SDK `8.0.428` с установленным workload `android` (манифест `34.0.154/8.0.100`). Системный `C:\Program Files\dotnet` (SDK `8.0.428`, `10.0.404`) для Android-сборки непригоден: workload туда поставить нельзя, `global.json` закрепляет band 8.
- Рабочий Android SDK: `.tools\android-sdk` (`platforms\android-34`, `build-tools\34.0.0`, `platform-tools\`). Системный `C:\Users\USER\AppData\Local\Android\Sdk` содержит `build-tools` 35/36/36.1/37, `platforms` android-35/36/36.1, `emulator`, `ndk`, `system-images`, но **не доступен на запись** из агента — использовать только для emulator/AVD и чтения.
- JDK: для Android-сборки `C:\Program Files\Java\jdk-17` (ставится в `JAVA_HOME` через `scripts/env.ps1`); `java` в PATH — JDK 27, для Android-тулзов не использовать.
- AVD: `ExpoAVD` (`%USERPROFILE%\.android\avd\ExpoAVD.avd`) — переиспользовать для смоук-тестов; `adb` (TCP 5037) внутри песочницы работает.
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
- Артефакты `NBTUtil` (чистые сборки `-m:1 -nr:false`, git HEAD `efe7640`): `NBTUtil\bin\Release\net8.0\NBTUtil.dll` 31 232 B sha256 `97CB2689834B261B50772C815D91370C42F72FA382FE7756E4BEDE85F3F73EE4` (FileVersion `1.0.1.0`), рядом лежат транзитивные `NBTModel.dll` 61 440 B и `Substrate.dll` 351 744 B (`ProductVersion 1.3.9+efe7640…` — наша vendored-сборка, НЕ легаси 353 792 B / `1.3.11.0`); `NBTUtil.deps.json` фиксирует цепочку `NBTUtil → NBTModel → Substrate` (все `type: "project"`). Доказательства запуска (включая `--printtree`/`--json` на реальном `level.dat`) — `report.md` §4.
- Артефакты модели (после предписанной последовательности сборок, `-m:1 -nr:false`, git HEAD `551106d9`): `NBTModel\bin\Debug\net8.0\NBTModel.dll` 70 144 B sha256 `EC5747CE4A55A59080D008376DAD11B32408F4016BFA17696A7DD6BF4C48B806`; `NBTModel\bin\Debug\net8.0-android\NBTModel.dll` 70 144 B (sha256 не воспроизводится между чистыми сборками — `report.md` §6); `Substrate\bin\Debug\net8.0\Substrate.dll` 397 824 B sha256 `14F02BB11612931A5C9661CDB37A1274E377B3F6A1FA718629BCE75B45C12322`. При HEAD `efe7640` (финальный состав фазы 2) те же чистые сборки дают `0B700638…` (Debug net8.0), `36A0B379…` (Debug android), `833B699F…` (Release net8.0) и Substrate `D6B40BED…` — `report.md` §6.
- Поисковый механизм общий для desktop и Android: `NBTModel/Search/SearchWorker.cs` (`ISearchState`, `NameValueSearchState`, `SearchWorker` — `public`, namespace `NBTExplorer`, TFM-независимый); легаси-копия `NBTExplorer/SearchWorker.cs` удалена из кода и из csproj.
- `NBTModel` не содержит WinForms/GDI/P-Invoke: платформенные зависимости вынесены в делегаты `NBTModel.Interop.FormRegistry` и интерфейс `INbtClipboardController` — модель переносится на Android без правок UI-кода.
- Единственные условные компиляции в модели — 4 файла: `TagByteArrayDataNode.cs`, `TagIntArrayDataNode.cs`, `TagShortArrayDataNode.cs`, `TagLongArrayDataNode.cs`: `#if WINDOWS || ANDROID` в `CanEditNode` (hex-редактор массивов тегов есть и на десктопе, и на Android). `WINDOWS` определяется в самом `NBTModel.csproj` только для не-android flavor'ов, `ANDROID` для `net8.0-android` определяет workload (проверено компиляционным зондом).
- Substrate использует `System.Drawing` ровно в одном файле — `Substrate/Source/Data/MapConverter.cs` (карты мира → bitmap). Он исключён из `net8.0`-сборки `Substrate/Substrate.csproj`; остальной кластер `Substrate.Data.Map*` компилируется и присутствует в dll. `NBTModel`/`NBTUtil` `Substrate.Data` не используют (состав и исключения — `report.md` §2).

## Root allowlist

В корне репозитория разрешены только:

- `AGENTS.md`, `README.md`, `LICENSE.txt`, `.gitignore`, `.gitattributes`, `NBTExplorer.sln`, `global.json`, `Directory.Build.props`
- директории кода: `NBTExplorer/`, `NBTModel/`, `NBTUtil/`, `Substrate/`, `NBTExplorer.Android/`, `Tests/`, `scripts/`
- `References/` (легаси-бинарь Substrate), `NBTExplorer.Installer/` (WiX, только Windows), `examples/` (референсные документы, read-only)
- gitignored рабочие области: `bin/`, `obj/`, `dist/` (готовые APK: `dist/apk/*.apk`), `.tools/` (локальный DOTNET_ROOT, если используется), `.tmp/`, `.android-build/`, `Staging/`, `UpgradeLog*.htm`

Временные скрипты (`tmp-*.ps1`, `tmp-*.mjs`, `tmp-*.cs`) удалять после использования. `examples/` и чужие референс-артефакты не коммитить в состав сборки (в git они не участвуют).
