<!-- dms-topic: GUIDE-QUALITY -->
<!-- dms-category: Uživatelská příručka -->
<!-- dms-order: 40 -->
# Quality – pracovní postup zakázek

Quality modul spojuje kmenová data kvality, tiskové verze, výrobní zakázky a úkoly. DMS načítá výrobní údaje z FASTEC MES; kontrolu kvality a uvolnění zakázky provádí pracovník QA.

## Dvě čísla zakázky
- **9200** – číslo zakázky vedené v QA. Používá se pro otevření zakázky v QO02, QO03 a QO06.
- **2000** – číslo výrobní zakázky z MES. Po přiřazení umožňuje sledovat stav výroby a množství.
- Obě čísla ověřte podle plánování. Číslo 9200 nelze odvodit z čísla 2000.

## A. Zakázka je nejprve v MES
1. Otevřete [QO05](dms:QO05). Nové nearchivované zakázky se načítají automaticky při otevření, obnovení tlačítkem a každých 15 minut, dokud je přehled otevřený.
2. Zvolte **Převzít z MES** a vyberte čekající registraci podle čísla 2000.
3. Zkontrolujte rozpoznanou tiskovou verzi, SAP artikl a cílové množství MES. Zadejte číslo 9200 z plánování.
4. Zvolte **Převzít do QA** a potvrďte zobrazené údaje. DMS založí QA zakázku nebo doplní vazbu do odpovídající existující zakázky.
5. V [QO02](dms:QO02) doplňte údaje kvality a úkoly; v [QO03](dms:QO03) lze vše zkontrolovat bez editace.

## B. Kvalita zná nejprve číslo 9200
1. Otevřete [QO01](dms:QO01) a zadejte číslo 9200 z plánování.
2. Pod číslem zakázky klikněte na **Převzít z MES**. Číslo 9200 je v dialogu předvyplněné a nelze je změnit.
3. Vyberte čekající registraci 2000. Pokud v seznamu není, zadejte přesné číslo 2000 a klikněte na **Načíst z MES**. DMS načte aktuální výrobní údaje a založí čekající registraci, pokud ještě neexistuje.
4. Zkontrolujte Baan/tiskovou verzi, SAP artikl a množství. Klikněte na **Převzít do QA** a potvrďte. Tím se zakázka uloží přímo z údajů MES a otevře se [QO02](dms:QO02) pro doplnění ostatních údajů. Neuložené údaje původního formuláře se do tohoto alternativního založení nepřenášejí.
5. Pokud číslo 2000 ještě není známé, založte zakázku běžně přes QO01 (F8) a vazbu doplňte později stejným tlačítkem v QO02, případně přes QO05. Před převzetím z QO02 uložte případné rozpracované změny.

## Přidělení zakázky z přehledu výroby
V [ORD10](dms:ORD10) najděte výrobní zakázku 2000. Ve sloupci QA zvolte **Registrovat** nebo **Čeká na QA**, doplňte číslo 9200 a potvrďte převzetí. U již propojené zakázky slouží akce **Otevřít QA** k otevření existujícího záznamu. [MESORD](dms:MESORD) zobrazuje přiřazené číslo 9200 v detailu výroby; vazba se tam přímo nevytváří.

## Tisková verze a Baan
MES může používat například `14393.103.99028`, zatímco QA eviduje `0114393103.99028`. DMS rozpoznává odpovídající formát. Pokud tisková verze chybí, je nejednoznačná nebo neodpovídá evidovanému SAP artiklu, převzetí se zastaví. Nesrovnalost řešte v kmenových datech, nikoli náhradní zakázkou.

## Práce po založení
- [QO02](dms:QO02) – upravte údaje, třídu kvality, termíny, poznámky a úkoly.
- [QATASK](dms:QATASK) – sledujte úkoly tiskových verzí i jednotlivých zakázek.
- [QO05](dms:QO05) – sledujte stav QA a dostupné údaje MES: stav výroby, plán, OK a NOK.
- [QO06](dms:QO06) – uvolněte nebo zablokujte zakázku po provedení požadovaných kontrol. Stav výroby MES není schválením kvality.

## Nastavení a řešení potíží
Kmenová data a tiskové verze spravujte v [QA00](dms:QA00) a [QA05](dms:QA05). Číselníky a výchozí zakázkové úkoly (například Laborka) spravujte v [QASET](dms:QASET).

Při výpadku MES mohou zůstat dostupné stávající QA záznamy; údaje o výrobě mohou být zastaralé. Sledujte hlášení o synchronizaci. Při neshodě množství nebo neúspěšném převzetí nejdříve ověřte existující vazbu a teprve poté opakujte akci. Změny QA a registrace jsou auditovány; oprávnění uživatelé je mohou dohledat v [LOG03](dms:LOG03).

**F1** otevře nápovědu aktuální transakce, pokud je povolena v nastavení uživatele.
