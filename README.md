# NBTExplorer

NBTExplorer — редактор NBT-данных для всех распространённых источников NBT, в первую очередь для игровых данных [Minecraft](http://www.minecraft.net).

Это форк [jaquadro/NBTExplorer](https://github.com/jaquadro/NBTExplorer) (MIT), модернизированный на **.NET 8**:

* **десктопная WinForms-версия** (`NBTExplorer/`) переведена с .NET Framework 2.0 на **.NET 8** (`net8.0-windows`) — служит эталонным UI и средством headless-проверок модели;
* **Android-версия** (`NBTExplorer.Android/`) — нативное приложение на **.NET for Android** (`net8.0-android`, фреймворковые Android-view, без MAUI и AndroidX) с полным паритетом с десктопом: дерево тегов, все типы тегов, region/cubic-region, поиск и замена по правилам, hex-редактор (с режимом Text View), контекстное меню, undo, JSON-экспорт, браузер файлов с подсказками и открытие по «Открыть с помощью».

Общая модель NBT вынесена в платформенно-независимую библиотеку `NBTModel` (`net8.0` + `net8.0-android`); консольный инструмент `NBTUtil` (печать дерева / JSON-экспорт) работает на любой платформе с .NET 8.

## Поддерживаемые форматы

Чтение и запись (на Android сохранение — стандартный big-endian NBT):

* обычные NBT-файлы (`.dat`, `.nbt`, `level.dat` и т.п.), **включая little-endian формат Minecraft PE** — определяется автоматически по заголовку;
* schematic-файлы (`.schematic`, `.bpt`);
* несжатые NBT-файлы (`.dat_mcr`, например `idcounts.dat`);
* region-файлы Minecraft (`.mcr`);
* anvil-файлы Minecraft (`.mca`);
* cubic chunks region-файлы (`r2*.mcr`, `r2*.mca`).

Расширения, зарегистрированные в Android-версии («Открыть с помощью»): `.dat`, `.dat_old`, `.dat_mcr`, `.nbt`, `.schematic`, `.bpt`, `.rc`, `.mca`, `.mcr`.

## Системные требования

### Windows (десктоп)

Windows 10 или новее, .NET 8 Runtime. Сборка из исходников — .NET SDK 8 (см. `AGENTS.md`).

### Android

Устройство с Android 5.0 (API 21) и новее; целевая версия API — 34. Готовый подписанный APK — `dist/apk/NBTExplorer-1.1.0-release.apk` (сборка — командой `dotnet publish` из `AGENTS.md`). Для чтения/записи файлов мира приложению требуется разрешение «Доступ ко всем файлам» (MANAGE_EXTERNAL_STORAGE) либо выбор каталога через системный диалог.

### Прочее

Легаси-версии под Mono (Linux) и отдельная Mac-версия из этого форка исключены: десктопная часть — только Windows/.NET 8. Кроссплатформенные компоненты (`NBTModel`, `NBTUtil`) работают на любой ОС с .NET 8.