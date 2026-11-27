# Tests/Fixtures — манифест фикстур

Фикстуры лежат в `Tests/Fixtures/Substrate.Tests/` (в тестах — корень фикстур). Пути в таблице —
**относительно `Tests/Fixtures/Substrate.Tests/`**; путь передаётся тестовому раннеру как
`--fixtures=<repo>\Tests\Fixtures` (раннер сам спускается в `Substrate.Tests`).

Итог: **25 файлов, 174 645 B** (из них 20 файлов открываются как NBT, 4 `session.lock` — нет,
1 `1_7_10-survival/region/r.0.0.mca` — region-контейнер, не NBT-файл).

## Происхождение

Upstream: `https://github.com/minecraft-dotnet/Substrate` (бывший `jaquadro/Substrate`), лицензия
**MIT**, ветка `master`, коммит `d8438bc3bc2540ad0551a48bd710b58ba2ebe375`, каталог
`Substrate.Tests/Data`. Файлы — реальные снапшоты миров Minecraft разных версий (сохранения,
полученные прогоном тестов самого Substrate), а не синтетика: они покрывают gzip-NBT
(`level.dat`, `level.dat_old`, `level.dat_mcr`, `data/*.dat`) и Anvil-контейнер региона
(`region/r.0.0.mca`).

## Назначение

- `*/level.dat` — основной round-trip-тест модели (чтение → мутация тегов → `Save()` → перечитывание);
- `*/level.dat_old` — second-copy мира: проверяется, что модель не зависит от имени файла и что
  `Save()` не портит дубликат (в этих фикстурах он отличается от `level.dat` только `LastPlayed`);
- `*/level.dat_mcr` — «pre-region»-снимок мира (все спавн-координаты нулевые, `initialized: 0`) —
  отдельная форма того же wire-протокола;
- `*/data/Mineshaft.dat`, `*/data/villages*.dat` — структуры генерации: большие `TAG_List`/вложенные
  `TAG_Compound` с ключами вида `[10,33]` (несовпадающими с именем тега) и пустые списки;
- `*/session.lock` — негативный контроль: 8-байтный lock-файл, который НЕ должен парситься как NBT
  (`NbtFileDataNode.TryCreateFrom` обязан возвращать `null`);
- `1_7_10-survival/region/r.0.0.mca` — Anvil region (35 чанков) для тестов `RegionFileDataNode`:
  перечисление чанков, разбор дерева чанка, timestamps, удаление чанка.

## Целостность

Раннер перед прогоном сверяет каждый файл таблицы по размеру и SHA-256; несоответствие — прогон
падает. Исходные фикстуры в тестах **только для чтения**: мутации выполняются в копиях внутри
`--workdir` (по умолчанию `<repo>\.tmp\tests-work`).

| Путь | Размер, B | SHA-256 |
| ---- | --------: | ------- |
| `1_6_4-survival/data/Mineshaft.dat` | 4397 | `906506495CC4BF718BC601E717BC1DB18B2A37E02C463CD96652966A858966D3` |
| `1_6_4-survival/data/villages.dat` | 57 | `F9E6359C962BA26730B3C5241BAE0D4D661A980C0DF59A8529F440E7F9CA4988` |
| `1_6_4-survival/level.dat` | 926 | `349A55480FA59163D443FD87ABF3C4B50DD751CEE14B474ED9A60E9CC2E1997C` |
| `1_6_4-survival/level.dat_mcr` | 391 | `0F4BD504981CE83B70623AE5DB4EB706685F2044523284CC2CF695227CAD90CA` |
| `1_6_4-survival/level.dat_old` | 926 | `771D344F0291469AEB77078CD7A4F4063B09ECB6832C562118F9A88C6C8FD66D` |
| `1_6_4-survival/session.lock` | 8 | `C1D608037D15DF8FCD02D8897DD9D2A97537AC115330F9EBB6FC126C8968C7FB` |
| `1_7_10-survival/data/Mineshaft.dat` | 3484 | `9E7B9FA9FC3E6CD7AEBDAB32E7CFB84144B978ED04E6964FD4132F03FA641E6B` |
| `1_7_10-survival/data/villages.dat` | 56 | `65056A4A57DC8D32D20ED3A5A33F01B0632019C94671995B6DFD73E24A57E6F6` |
| `1_7_10-survival/level.dat` | 924 | `ADBD52860AE89445D432912666A0205F39A5A530EF54E0ACFBA6CB325913720D` |
| `1_7_10-survival/level.dat_mcr` | 394 | `9C9EFFCB65FB080139A6AA7F2A41DADF123D1785E616F4AEB7E8D15A4FFA2827` |
| `1_7_10-survival/level.dat_old` | 925 | `F2662FD0BFC0B3717B74263467660AF4D9023A420236819B1E977FF0A878968F` |
| `1_7_10-survival/region/r.0.0.mca` | 151552 | `0B26A4BDBFC22BB09328E009D2C48CD6458482B03035C507959C78E958B75E3D` |
| `1_7_10-survival/session.lock` | 8 | `F169E230E09E5E9465A0F2CFD551712AA08AECB61BFF0802657049D28683F94A` |
| `1_8_3-survival/data/Mineshaft.dat` | 4592 | `682BCE8668CB5A64DE27295941E7B0C4ADCAD8102E04C37020C488548C714E16` |
| `1_8_3-survival/data/villages_end.dat` | 56 | `A4AC1D8A64B55BD818769B31E0EBFC92DCABF88C02860230C97AB25AD6874DD4` |
| `1_8_3-survival/data/villages_nether.dat` | 56 | `A4AC1D8A64B55BD818769B31E0EBFC92DCABF88C02860230C97AB25AD6874DD4` |
| `1_8_3-survival/data/villages.dat` | 56 | `A4AC1D8A64B55BD818769B31E0EBFC92DCABF88C02860230C97AB25AD6874DD4` |
| `1_8_3-survival/level.dat` | 1140 | `4858C101B70065BE3BE67268F3EA43BA2CBBAC25961119D741AF59F0CB7D3B57` |
| `1_8_3-survival/level.dat_mcr` | 616 | `2FF6DC3E2B690FA1C40BD47E612C09E8E7F727C696164AEB8DDFCAFC42AED9BA` |
| `1_8_3-survival/level.dat_old` | 1140 | `568BE632CB03CEC2378016C06AB6C1FDCD27C8F438C1FD6AA15CB431C59BED6B` |
| `1_8_3-survival/session.lock` | 8 | `980E59C0831A2F5D32E3E4FE28DF2522A6DC397C3C9E6F349D1F3E26B83892FF` |
| `1_8_7-survival/level.dat` | 1157 | `79918CDF5E221E546C8EAF9E8170EA988F00325F249C628FD31850C3A3B8598B` |
| `1_8_7-survival/level.dat_mcr` | 611 | `71E839D9190F5986858FB681693EB9662400866D6945D59796AD551EE30D3FCE` |
| `1_8_7-survival/level.dat_old` | 1157 | `A65EBF9362E9847C3F819378B1C938EAAC2433233166E2E06B0D59115B25B24E` |
| `1_8_7-survival/session.lock` | 8 | `5E79B7476B2AECE9B3BE213CFC53281B925BE4E5947BF5FDBCCD315B1AF16828` |
