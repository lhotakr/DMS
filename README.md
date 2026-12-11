# DMS Scheduler – dvojí sestavení (.NET 9 / .NET 10)

Výchozí stav: lhotakr/DMS master, commit `8253c462d6df81c884585a67517152034335e1a6` (11. 12. 2026). Navazuje na již aplikovaný stabilizační patch. Není nutné jej aplikovat znovu. Tento balíček neupravuje frontu, historii, data, úlohy ani nastavení služby.

## Instalace bez Gitu

Zavři Visual Studio. Rozbal ZIP, otevři běžný Windows PowerShell v rozbalené složce. Skripty podporují PowerShell 5.1; nevyžadují správce. Výchozí cesta je `C:\Users\rlhotak\DevelopmentEnv\DMS`.

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\Apply-DMS-DualBuild.ps1 -CheckOnly
powershell -NoProfile -ExecutionPolicy Bypass -File .\Apply-DMS-DualBuild.ps1
```

Druhý příkaz spouštěj jen po `CHECK ONLY OK`. Jinou cestu lze zadat parametrem `-Root`. Skript před zápisem ověřuje přesný počet výskytů nahrazovaných kotev v sedmi souborech, zachovává BOM a styl konců řádků, kontroluje XML projektů a vytváří zálohu v `%TEMP%\DMS_DualBuild_Backup_<id>`. Při chybě zápisu obnovuje dotčené původní soubory. Aplikace se záměrně zastaví, pokud cílové kotvy neodpovídají výchozímu stavu. Záloha obsahuje relativní cesty od kořene repozitáře; případný návrat proveď zkopírováním odpovídajících souborů zpět při zavřeném Visual Studiu.

## Co se mění

- `DMS.Scheduler` a `DMS.Scheduler.SmokeTests`: výchozí `net9.0`, serverové `net10.0` výhradně s `-p:DmsServerBuild=true`.
- `DMS.Desktop` zůstává `net9.0-windows`. Hosting a DependencyInjection jsou sjednoceny na `10.0.15` stejně jako stávající serverové knihovny. SQLite `10.0.11` je již v aktuálním masteru a zůstává nezměněn.
- `DMS.Integration.Mes` zůstává `net9.0`. SqlClient `8.0.0` má cílový framework .NET 10; proto obě sestavení použijí společnou verzi `7.1.2`, kompatibilní s .NET 9 i 10. Před nasazením ověř běžné připojení k MES a funkci výkazů v DEV. Přechod mezi hlavními verzemi databázového ovladače vyžaduje tuto akceptaci; konfiguraci SQL neměníme.
- Oba serverové publikační skripty předávají `DmsServerBuild=true` a kontrolují, že sestavení skutečně obsahuje běh .NET 10 nejméně 10.0.15.
- JOB10 při ručním spuštění přijímá pouze lokální binárky s `net9.0` ve vlastním runtimeconfig. Existující ruční zpracování jinak zůstává zachováno.
- Sdílené knihovny zůstávají na .NET 9; serverový scheduler je načte v běhovém prostředí .NET 10. Nezavádí se globální pin SDK ani druhá větev projektu.

Zdroje ověření kompatibility: https://www.nuget.org/packages/Microsoft.Data.SqlClient/7.1.2 ; https://www.nuget.org/packages/Microsoft.Extensions.Hosting.WindowsServices/10.0.15 ; https://www.nuget.org/packages/Microsoft.Extensions.DependencyInjection/10.0.15 ; https://learn.microsoft.com/en-us/dotnet/core/porting/versioning-sdk-msbuild-vs

## Vývojový počítač a testy

Visual Studio 2022 používej s aktuální řadou 17.14 a SDK 9. Pro serverový publish měj vedle něj nainstalovaný stabilní SDK 10. Ověř v běžném PowerShellu `dotnet --list-sdks`. Pro vydání serveru samotný Visual Studio 2026 není nutný.

```powershell
# Ověření pouze lokální verze (nevyžaduje SDK 10)
powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-DMS-DualBuild.ps1 -LocalOnly

# Ověření obou verzí (vyžaduje SDK 9 a 10 a příslušná běhová prostředí)
powershell -NoProfile -ExecutionPolicy Bypass -File .\Test-DMS-DualBuild.ps1
```

Skript vybírá konkrétní stabilní SDK 9/10 pomocí dočasného global.json mimo repozitář, sestavuje jednotlivé projekty (nikoli instalátor vdproj), ověřuje runtimeconfig a spouští existující smoke testy v obou běhových prostředích. Po serverovém testu obnoví lokální NuGet assets. Při chybě build/test zastaví. Testy nevolají produkční databázi ani skutečné doručování. Ověření připojení k MES a reálného doručení proveď odděleně v DEV s testovacím výkazem do bezpečné výstupní složky, bez produkčních příjemců.

Poté otevři znovu Visual Studio, proveď sestavení Ctrl+Shift+B. Pokud návrhář ještě hlásí neaktuální chyby XLS0414, zavři jej, obnov balíčky a znovu otevři řešení. Neprováděj hromadnou aktualizaci balíčků NuGet na 11.x.

## Publikace na server

V běžném PowerShellu (mimo Developer PowerShell VS 2022):

```powershell
cd 'C:\Users\rlhotak\DevelopmentEnv\DMS'
dotnet --version
powershell -NoProfile -ExecutionPolicy Bypass -File .\Publish-DMS-Scheduler-NET10.ps1 -OutputDirectory 'C:\temp\DMS_Scheduler_NET10_DualBuild'
```

Vyber dosud neexistující výstupní složku pro každé další vydání. Výsledný `DMS_Scheduler_win-x64_selfcontained.zip` obsahuje celý serverový běh .NET 10. Po publikaci, před návratem k práci ve VS, spusť ještě `Test-DMS-DualBuild.ps1 -LocalOnly`, aby byly obnoveny lokální NuGet assets. Souběžně se serverovým buildem neprováděj build ve Visual Studiu.

IT předávej celý nový serverový ZIP a předchozí `Install-DMS-Scheduler-Release.ps1`; postup instalace služby a stávající konfigurace zůstávají stejné. Na serveru se neinstaluje SDK. Službu neaktualizuj před úspěšnými testy a ověřením výkazu v DEV.

## Stav ověření tohoto patche

Statická kontrola kotev proti uvedenému GitHub masteru. V prostředí přípravy není Windows PowerShell ani .NET SDK, takže kompilace, běh testů a instalace služby nebyly provedeny. Testovací skript je určen pro vývojový počítač. GitHub master není přímo změněn. .NET 9 je již mimo podporu Microsoftu; jeho ponechání je přechodné řešení pro stávající Visual Studio, ne cílová dlouhodobá produkční platforma.
