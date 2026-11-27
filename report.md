# report.md — база знаний NBTExplorer → Android

Архитектура as-is/to-be, статус сборки, заметки по портированию Substrate и Android, ловушки. Финальные факты — без истории. Правила агенту — в `AGENTS.md`.

## 1. Кодовая база as-is

Решение `NBTExplorer.sln` (Visual Studio 14, legacy non-SDK csproj, все C#-проекты — `TargetFrameworkVersion = v2.0`):

| Проект | Тип | Ключевое |
| ------ | --- | -------- |
| `NBTExplorer/` | WinExe (WinForms) | `Program.cs` (глобальные обработчики исключений, `error.log` в `%APPDATA%\NBTExplorer`), `Windows/MainForm.cs` (~35 КБ) + `MainForm.Designer.cs` (~51 КБ), `Controllers/{NodeTreeController,RuleTreeController,ExplorerBarController}.cs`, `SearchWorker.cs`, `Vendor/Be.Windows.Forms.HexBox/**` (hex-редактор, GDI+), `Vendor/MultiSelectTreeView/**`, `Windows/Search/{String,Value,Wildcard}RuleForm` (редакторы правил поиска), `Windows/FindReplace.cs`, `Windows/FindBlock.cs` (поиск блоков), `Windows/EditHex.cs`, `Windows/About.cs`, `Interop.cs` (P/Invoke Win32 clipboard) |
| `NBTModel/` | Library, namespace `NBTExplorer.Model` | `Data/Nodes/*` — иераргия `DataNode` → `{DirectoryDataNode, NbtFileDataNode, RegionFileDataNode, RegionChunkDataNode, CubicRegionDataNode, Tag*DataNode}`; `Search/SearchRule.cs` (правила wildcard/string/value + парсер `FilterExpressionParser.cs`); `NbtPath.cs`; `Utility/{NaturalComparer,SnapshotList}`; `Interop/{FormRegistry, NbtClipboardController, NbtClipboardData}` |
| `NBTUtil/` | console | `NDesk/Options.cs`, `Ops/{Print,PrintTree,Edit,SetList,Json}Operation.cs`, `TypePrinter.cs` |
| `NBTExplorer.Installer/` | WiX `.wixproj` | только Windows-установщик |
| `NBTExplorer/NBTExplorerMac.csproj` + `NBTExplorer/Mac/**` | MonoMac (Objective-C binding) | **мёртвый код**, в solution не подключён, не переносится |

Граница платформ в модели уже есть и она тонкая:

- `NBTModel/Interop/FormRegistry.cs` — статические делегаты (`MessageBox`, `EditString`, `CreateNode`, `EditTagScalar`, `EditByteArray`, `RenameTag`), которые UI-проекты присваивают при старте. Модель вызывает их, не зная про UI.
- `NBTModel/Interop/NbtClipboardController.cs` — статический фасад над `INbtClipboardController`; desktop реализует через Win32 (`Windows/NbtClipboardControllerWin.cs`), Android реализует через `Android.ClipboardManager` с приватной сериализацией поддерева.
- `#if WINDOWS` встречается только в 4 `Tag*ArrayDataNode` (CanEditNode). Для Android-редактора массивов (hex) эти `#else`-ветки — точка включения.

`NBTModel` и `NBTUtil` не ссылаются на WinForms/GDI. UI-слой `NBTExplorer/` на Android не переносится: `Controllers/{NodeTreeController,RuleTreeController,ExplorerBarController}.cs` жёстко привязаны к WinForms (`TreeView`, `MultiSelectTreeView`, `ToolStripMenuItem`, `ToolStrip`, `ImageList`) — проверено grep'om. На Android эти роли выполняют собственные классы поверх `DataNode`-абстракций модели (плоский `RecyclerView`-адаптер, меню из `GroupCapabilities`).

Исключение: **`NBTExplorer/SearchWorker.cs` (211 строк) платформо-независим** (`using` только `System.Collections.Generic`, `System.Diagnostics`, `System.Globalization`, `NBTExplorer.Model`) — `ISearchState`/`NameValueSearchState`/`SearchWorker` с `IEnumerator<DataNode>`-итерацией, прогрессом, отменой и callbacks. План: перенести этот файл в `NBTModel` (namespace `NBTExplorer.Model`), чтобы desktop и Android использовали один и тот же поисковый механизм (паритет поведения поиска).

## 2. Зависимость от Substrate

`NBTModel` использует два namespace бинаря `References/Substrate.dll`:

- `Substrate.Nbt` — `TagNode`/`TagNode*` (все 14 типов, включая nonstandard `TAG_SHORT_ARRAY`), `NbtTree` (чтение/запись со сжатием gzip), `TagNodeCompound`, `NbtVerifier`, `TagType`.
- `Substrate.Core` — `RegionFile` (mcr/mca, `HasChunk`/`DeleteChunk`/`Close`), `RegionKey`, `RegionChunk`/chunk-контейнеры, `NBTFile`, `CubicRegionFile`-хелперы (`NBTModel/Data/CubicRegionFile.cs`).

Бинарь собран под net2.0 → не может быть reference'ом для `net8.0*`. Решение: **vendoring исходников** `minecraft-dotnet/Substrate` (MIT) в `Substrate/Source/**` + SDK-style csproj на `net8.0`.

Состав `net8.0`-сборки (`Substrate/Substrate.csproj`, SDK-style, `TargetFramework=net8.0`, `AssemblyName=Substrate`, `RootNamespace=Substrate`, `Version=1.3.9` / `AssemblyVersion=FileVersion=1.3.9.0` — как в легаси `Properties/AssemblyInfo.cs`). `PackageReference`'ов нет — библиотека полностью self-contained (gzip/deflate — вендор `Vendor/DotNetZip/Zlib`):

- Компилируется **183 .cs**: `Source/**` = 171 (корень 44, `Core` 30, `Entities` 43, `Nbt` 32, `TileEntities` 13, `Data` 8, `ImportExport` 1) + `Vendor/DotNetZip/Zlib/**` = 13. Проверять фактический состав так: `dotnet msbuild Substrate\Substrate.csproj -getItem:Compile`.
- Эталон списка — `legacy/Substrate (NET2).csproj`: он перечисляет ровно все `Source/**` + `Vendor/**` .cs с диска (плюс `Properties/AssemblyInfo.cs`), расхождений нет.
- **ИСКЛЮЧЕНО из компиляции** (файлы остаются в репозитории):
  - `legacy/**` (`AssemblyInfo.cs`, `Substrate (NET2).csproj`) — легаси-`AssemblyInfo.cs` дал бы дубли атрибутов сборки (CS0579) к генерируемым SDK; оригинальный csproj оставлен как эталон состава.
  - `Source/Data/MapConverter.cs` — единственный файл Substrate с `System.Drawing`/`System.Drawing.Imaging` (GDI+); `System.Drawing.Common` нет в офлайн-кэше NuGet и он не поддерживается на `net8.0-android`. От `MapConverter` не зависит ни один другой файл Substrate, поэтому весь кластер карт мира компилируется и присутствует в dll: `Substrate.Data.Map`, `MapFile`, `MapManager`, `IMapManager`, `DataManager`, `BetaDataManager`, `DataIOException`. Реальная потеря — только конвертация карты мира в bitmap (`MapConverter.BitmapToMap`/`MapToBitmap`).
- **Потери для потребителей нет**: grep по `NBTModel\` и `NBTUtil\` — 0 вхождений `Substrate.Data` / `Map` / `MapConverter` / `GetDataManager`. Модель использует только `Substrate.Nbt` и `Substrate.Core`.
- **Исходники Substrate НЕ изменены** (ни одного файла): `net8.0`-компиляция прошла без правок. Удалённых в net8.0 API в vendored-коде нет (`BinaryFormatter`/`AppDomain.CreateDomain`/`Thread.Abort`/Remoting не встречаются); `FileStream(path, mode, access, FileShare)` в `Core/NBTFile.cs` и `Core/RegionFile.cs` в net8.0 живы; `Encoding.GetEncoding("iso-8859-1")` в вендоре (`GZipStream`) доступен и без `CodePagesEncodingProvider`.
- Подавленные предупреждения — `NoWarn` в `Directory.Build.props`: `CS1591` (легаси без XML-комментариев), `NU1900` (офлайн: NuGet не отдаёт данные об уязвимостях, §6), `SYSLIB0011` (легаси-атрибуты сериализации), `SYSLIB0051` (см. ниже), `CA1416` (platform-compatibility для кросс-платформенных проектов). Дополнительно в `Substrate/Substrate.csproj`: `CS0108` (`IRegion.GetChunkRef`/`IRegion.CreateChunk` скрывают одноимённые члены `IChunkContainer` — легаси-hiding с идентичными сигнатурами, `Source/Core/RegionInterface.cs:87,97`) и `CS0649` (мёртвое не инициализируемое поле `TagEventArgs._parent`, `Source/Nbt/NbtVerifier.cs:34`).
- Сериализационные ctor'ы оставлены как есть (публичный API легаси-исключений не меняется, шум гасит `SYSLIB0051`): `[Serializable]` + `protected X (SerializationInfo, StreamingContext)` в 5 классах — `Source/SubstrateException.cs`, `Source/PlayerIOException.cs`, `Source/LevelIOException.cs`, `Source/Nbt/NbtIOException.cs`, `Source/Data/DataExceptions.cs`. Diagnostic `SYSLIB0051` реально срабатывает ровно в одной точке — `Source/SubstrateException.cs:43` (вызов устаревшего базового ctor `Exception(SerializationInfo, StreamingContext)`); в остальных классах база — собственный родительский ctor. Бинарная сериализация этих исключений на net8.0/Android недоступна — это осознанно.
- Публичная surface собранной dll: **287 публичных типов** (всего 372); `Substrate.Nbt.TagNode*` (включая nonstandard `TagNodeShortArray`/`TagNodeLongArray`), `Substrate.Core.{RegionFile,NBTFile,Region,RegionManager}`, `Substrate.ImportExport.Schematic` — присутствуют; `Substrate.Data.MapConverter` — отсутствует (см. выше).

Сверка API с легаси-бинарём **выполнена** (одноразовый анализатор на `System.Reflection.Metadata`/`PEReader`, `.tmp/apidiff`, вывод — `.tmp/apidiff-result.txt`; сравнивались публичные и protected типы/методы/поля/свойства):

- `References/Substrate.dll` (net2.0) — **3248** записей, `Substrate/bin/Debug/net8.0/Substrate.dll` — **3213**;
- расхождение ровно одно: кластер `Substrate.Data.MapConverter` + `Substrate.Data.ColorGroup` (35 записей, GDI) — см. исключения выше;
- **в новой сборке нет ничего лишнего** относительно легаси (0 записей) — расхождений в `Substrate.Nbt` и `Substrate.Core` (включая protected-члены `Substrate.Core.RegionFile`, от которого наследуется `NBTExplorer.Model.CubicRegionFile` в `NBTModel/Data/CubicRegionFile.cs`) нет.
- Метод сверки на будущее: `dotnet build .tmp\apidiff\apidiff.csproj -c Release -m:1 -nr:false` затем `apidiff.exe References\Substrate.dll Substrate\bin\<cfg>\net8.0\Substrate.dll ""`. Внимание: `TypeAttributes.NotPublic == 0`, проверять надо `attrs & VisibilityMask != Public`.

## 3. Android-слой (net8.0-android)

- Только workload `android` (без MAUI). APK — результат `dotnet publish -f net8.0-android`; подпись ключом `.tools\keystores\nbtexplorer.keystore` (генерация — `scripts/keystore.ps1`, alias `nbtexplorer`, store/key password `android`), вывод в `dist/apk/`.
- Хранилище Minecraft-данных на Android: Java-миры у сторонних лаунчеров и Bedrock-данные (`/sdcard/Android/data/com.mojang.minecraftpe/games/com.mojang/...`) доступны по путям ФС. Права: `MANAGE_EXTERNAL_STORAGE` (all-files access, вручную в настройках) — основной режим для файлового браузера; `ACTION_OPEN_DOCUMENT_TREE` (SAF) — запасной путь для Android 13+. Запись в region/level.dat требует реальных файловых потоков, поэтому SAF-директории используются через `DocumentFile` + копирование в кэш приложения.
- Дерево NBT: один сплющенный `RecyclerView` + `ListAdapter` (плоский список видимых узлов `DataNode`), expand/collapse через `DataNode.Expand()/Collapse()`, иконки типов тегов — из `Resources/drawable` (PNG уже есть в `NBTExplorer/Resources/*.png`, переименовываются в валидные Android-имена ресурсов: `[a-z0-9_]`).
- Hex-редактор: собственный `View` (отрисовка строк hex + ASCII, режим редактирования байта) вместо `Be.Windows.Forms.HexBox`.
- Жизненный цикл: `MainActivity` + состояние дерева сериализуется в `onSaveInstanceState`; фоновый поиск/сохранение — `CancellationTokenSource`, переживает поворот экрана за счёт ViewModel-обёртки (без MAUI — свой простой ViewModel).

## 4. Статус работ

| Фаза | Статус | Доказательство |
| ---- | ------ | -------------- |
| AGENTS.md + report.md (документация, разведка) | выполнено | — |
| Тулчейн: `.tools\dotnet8` + workload `android` + `.tools\android-sdk` (API 34) | выполнено | probe-APK `com.example.probe-Signed.apk` 9 555 772 B, `aapt dump badging` OK |
| `global.json` (SDK 8.0.428) | выполнено | `dotnet --version` → `8.0.428` |
| `scripts/env.ps1` (воспроизводимое окружение сборки) | выполнено | probe-сборка из-под `env.ps1` |
| Vendoring исходников Substrate в `Substrate/` | выполнено | 185 .cs (`Source` 171 + `Vendor/DotNetZip/Zlib` 13 + `legacy` 1) + 2 `LICENSE.txt` (MIT) |
| `Directory.Build.props` | выполнено | общие свойства (`LangVersion=latest`, `Nullable=disable`, `ImplicitUsings=disable`, `Deterministic`, `DebugType=portable`, `AllowUnsafeBlocks`) + `NoWarn` (CS1591, NU1900, SYSLIB0011, SYSLIB0051, CA1416) + условный android-блок свойств из §5 — см. §2 |
| `Substrate/Substrate.csproj` (net8.0) | выполнено | чистая сборка (`bin`/`obj` удалены) `dotnet build Substrate\Substrate.csproj -c Debug -m:1 -nr:false` → `Build succeeded. 0 Warning(s) 0 Error(s)`; `Substrate\bin\Debug\net8.0\Substrate.dll` 397 824 B, sha256 `2D0DCF93C9DF882B73D64A16BA1817B2063AAE3AC59C87AF55152EF68AA5D254`, `AssemblyVersion=FileVersion=1.3.9.0`, `AssemblyInformationalVersion=1.3.9+5e63d12989e4c9890e510e3cc3832d1c790cb0cb` |
| `NBTModel` → net8.0 | не начато | — |
| `NBTUtil` → net8.0 (headless-проверка модели) | не начато | — |
| WinForms `NBTExplorer` → net8.0-windows | не начато | — |
| Автотесты модели + фикстуры | не начато | — |
| Android: каркас приложения (манифест, разрешения, браузер файлов) | не начато | — |
| Android: дерево NBT (RecyclerView) | не начато | — |
| Android: редактирование/создание/удаление/rename тегов + clipboard | не начато | — |
| Android: поиск/замена + правила + фильтры | не начато | — |
| Android: hex-редактор | не начато | — |
| APK: подпись, `dist/apk/`, смоук-тест на AVD `ExpoAVD` | не начато | — |

## 5. Toolchain (рабочая конфигурация этой машины)

Всё тулчейное оборудование лежит **внутри workspace** (снаружи писать нельзя — см. §6), сборка полностью воспроизводима:

| Артефакт | Путь | Контроль |
| -------- | ---- | -------- |
| .NET SDK 8.0.428 (win-x64) | `.tools/dotnet8/` (архив `.tools/dl/dotnet-sdk-8.0.428-win-x64.zip`, 285 304 526 B, sha256 `3528049A139FA0E336E340C82C1266532F497A4BA439747ECA647078691C49C5`) | `dotnet --version` → `8.0.428` |
| Workload `android` | `.tools/dotnet8/packs/`: `Microsoft.Android.Sdk.Windows` 34.0.154, `Microsoft.Android.Ref.34`, `Microsoft.Android.Runtime.34.android-{arm,arm64,x86,x64}`, `Microsoft.NETCore.App.Runtime.Mono.android-*` 8.0.34, AOT-cross 7.0.20/8.0.34; манифест `34.0.154/8.0.100` | `dotnet workload list` → `android` |
| Android SDK (приватный) | `.tools/android-sdk/` = `platforms/android-34`, `build-tools/34.0.0`, `platform-tools/` | `aapt dump badging` работает |
| ├ platform API 34 | `.tools/dl/platform-34-ext7_r03.zip` 63 180 081 B, sha1 `1f2e9478d6a7601425ceaa553311dc43191f103d` (пакет `platforms;android-34` r3 из `repository2-3.xml`) | внутри zip каталог `android-34` |
| └ build-tools 34.0.0 | `.tools/dl/build-tools_r34-windows.zip` 58 253 258 B, sha1 `62cfde1b6fcc3ad12a4d2ba1b537e752768bfd47` | внутри zip каталог `android-14` → переименован в `34.0.0` |
| JDK | `C:\Program Files\Java\jdk-17` (только чтение) | `ValidateJavaVersion` проходит |

Инициализация окружения — `. .\scripts\env.ps1` (ставит `DOTNET_ROOT`, `PATH`, `ANDROID_HOME`, `JAVA_HOME`, workspace-кэши NuGet/TEMP, флаги отключения node-reuse). После этого: `dotnet build … -m:1 -nr:false`.

MSBuild-свойства, обязательные для Android-сборки — **зафиксированы в `Directory.Build.props`** (условный блок, применяется только к проектам с `net*-android`; ловушка с порядком вычисления props — в §6):

- `AndroidSdkDirectory=$(workspace)\.tools\android-sdk`
- `JavaSdkDirectory=C:\Program Files\Java\jdk-17`
- `AppSettingsDirectory=$(workspace)\.tools\dotnet8\.android-appdata` — иначе debug-keystore создается в `%LOCALAPPDATA%\Xamarin\Mono for Android` и сборка падает с `XAACD7019 UnauthorizedAccessException`.

Тулчейн проверен сборкой минимального `net8.0-android` приложения (probe удалён): получен `com.example.probe-Signed.apk` 9 555 772 B; `aapt dump badging` → `sdkVersion 21`, `targetSdkVersion 34`, `compileSdkVersion 34`.

Vendored Substrate (`Substrate/`): `Source/**` — 171 .cs (`Core` 30, `Data` 8, `Entities` 43, `ImportExport` 1, `Nbt` 32, `TileEntities` 13, корень 44), `Vendor/DotNetZip/Zlib/**` — 13 .cs, `legacy/` — оригинальные `AssemblyInfo.cs` и `Substrate (NET2).csproj` (эталон списка компилируемых файлов), `LICENSE.txt` (MIT, есть и `Vendor/DotNetZip/Zlib/LICENSE.txt`). `System.Drawing` встречается ровно в одном файле — `Substrate/Source/Data/MapConverter.cs`; он исключён из `Substrate/Substrate.csproj`, в сборку входит 183 из 184 .cs (детали — §2). Артефакт: `Substrate/bin/Debug/net8.0/Substrate.dll` (net8.0, 397 824 B, 1.3.9.0).

## 6. Pitfalls & dead ends

- **Запись вне workspace запрещена всегда.** `sandbox_permissions: danger-full-access` не помогает: `C:\Program Files\dotnet\packs`, `C:\Users\USER\.dotnet`, `%LOCALAPPDATA%\Android\Sdk\platforms\…`, `%LOCALAPPDATA%\Xamarin\…` дают `UnauthorizedAccessException`. Любой тулчейн и все кэши — только внутри workspace.
- `dotnet workload install android` в системный SDK (`C:\Program Files\dotnet`) недостижим; работает только в локальный корень `.tools\dotnet8`.
- `sdkmanager.bat` (`cmdline-tools\latest`) не может скачать манифесты (`Failed to download any source lists`) — не использовать. Платформы/инструменты скачиваются zip'ами с `dl.google.com/android/repository/` через `node` fetch и раскладываются вручную (имена пакетов и sha1 берутся из `https://dl.google.com/android/repository/repository2-3.xml`).
- `dotnet build -t:InstallAndroidDependencies` скачивает пакет, но не может установить его вне workspace (`Access to the path …\platforms\android-34 is denied`) — бесполезно в этой среде.
- **Многоузловой MSBuild в песочнице молча умирает**: `Build FAILED / 0 Error(s)` сразу после `Done executing task "MSBuild" -- FAILED` (цель `_ResolveAssemblies`). Причина — запрет именованных каналов для MSBuild-нод. Лечится `-m:1 -nr:false` + `MSBUILDDISABLENODEREUSE=1` + `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1`.
- NuGet пишет HTTP-кэш в `%LOCALAPPDATA%\NuGet\v3-cache` → `NU1301 … Unable to load the service index` (сеть при этом исправна). Лечится `NUGET_PACKAGES` + `NUGET_HTTP_CACHE_PATH` внутри workspace. Предупреждение `NU1900: … package vulnerability data` остаётся и **безвредно**.
- Сетевой git (`git clone/fetch/ls-remote`) падает: `sh.exe: *** fatal error - couldn't create signal pipe, Win32 error 5`. Локальные `git status/log/rev-parse/commit` работают. Исходники — `node` fetch + `tar`.
- `java` в PATH — JDK 27; Android-тулзы требуют jdk-17/jdk-21.
- `AssemblyName` Android-проекта не должен содержать дефис: генерируемый `__Microsoft.Android.Resource.Designer.cs` подставляет его как namespace → каскад `CS0116/CS1514/CS01022` в сгенерированном файле.
- При `targetSdkVersion >= 31` activity с intent-filter обязана иметь `android:exported`; в .NET for Android — `[Activity(Exported = true)]`, иначе `java.exe error AMM0000` на слиянии манифеста.
- `[Activity(MainAction = …, Category = …)]` в `Microsoft.Android.Sdk` 34 не компилируется (CS0246): использовать `[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryLauncher })]`.
- `dotnet --info`/`dotnet workload list` в песочнице падают на `Win32Exception (5)` (опрос процесса-родителя) — с `DOTNET_CLI_HOME`/`TMP` внутри workspace те же команды проходят.
- Legacy-свойства net2.0 csproj `<DefineConstants>TRACE;WINDOWS</DefineConstants>`: `WINDOWS` должен определяться только в desktop-проекте, иначе `Tag*ArrayDataNode.CanEditNode` теряет hex-редактирование массивов.
- `NBTExplorer/Info.plist`, `nbte.icns`, `Mac/*.xib`, `dead_bush.ico` — ресурсы desktop/Mac, в Android-сборку не входят; иконки приложения делаются заново через `Resources/mipmap-*` + adaptive icon.
- Эмулятор для смоук-тестов: WHPX установлен и пригоден (`emulator -accel-check` → `WHPX(10.0.26200) is installed and usable`), образ `system-images/android-36/google_apis_playstore/x86_64` и AVD `ExpoAVD` (target android-36) есть. Но каталог AVD (`%USERPROFILE%\.android\avd`) вне workspace недоступен на запись → запуск чужого AVD из агента невозможен. Рабочий путь: свой AVD внутри workspace через `ANDROID_AVD_HOME=$(workspace)\.tools\avd` + `avdmanager` из системных `cmdline-tools` (только чтение) + образ, скопированный/захардколленый в `.tools\android-sdk\system-images`, и запуск с `-read-only`. Либо смоук-тест на реальном устройстве пользователя.
- **`Directory.Build.props` вычисляется ДО тела проекта**: при обычном `dotnet build` (без `-f`) `$(TargetFramework)` в нём пуст, поэтому условие `Condition="…$(TargetFramework).Contains('-android')…"` никогда не истинно и `AndroidSdkDirectory`/`JavaSdkDirectory`/`AppSettingsDirectory` не доходят до `Xamarin.Android.Common.targets` (`GetAppSettingsDirectory` подставляет `%LOCALAPPDATA%\Xamarin\…` → `XAACD7019`). Рабочее условие в наших props: `$(TargetFramework)`/`$(TargetFrameworks)` (это global property при `-f …-android`) **ИЛИ** путь проекта содержит `NBTExplorer.Android`.
- .NET 8 SDK по умолчанию пишет git-хед в `AssemblyInformationalVersion` (`IncludeSourceRevisionInInformationalVersion=true`): `Substrate.dll` → `1.3.9+5e63d12989e4c9890e510e3cc3832d1c790cb0cb` (текущий `git rev-parse HEAD`). Следствие: при `Deterministic=true` байты (и sha256) dll всё равно меняются после каждого коммита — для сравнения артефактов либо игнорировать суффикс `+<sha>`, либо `-p:IncludeSourceRevisionInInformationalVersion=false`.
- Инкрементальная сборка НЕ перечитывает и не печатает легаси-предупреждения: `0 Warning(s)` в сборке без очистки `bin`/`obj` — не доказательство. Доказательство только после удаления `bin`/`obj` (первая чистая сборка vendored-Substrate: `CS0108` ×2, `CS0649` ×1, `SYSLIB0051` ×1 → после project-scoped `NoWarn` — 0).
- Проверка фактического состава компиляции без ручного сравнения списков `<Compile>`: `dotnet msbuild Substrate\Substrate.csproj -getItem:Compile` (работает в SDK 8.0.428; дал 183 item после `Compile Remove`).

