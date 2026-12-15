<!-- dms-topic: GUIDE-QUALITY -->
<!-- dms-category: User guide -->
<!-- dms-order: 40 -->
# Quality – order workflow

The Quality module connects quality master data, print versions, production orders and tasks. DMS reads production information from FASTEC MES; QA staff perform quality checks and release orders.

## Two order numbers
- **9200** – the QA order number used in QO02, QO03 and QO06.
- **2000** – the MES production order number used to link production status and quantities.
- Verify both numbers against the planning documents. The 9200 number cannot be derived from the 2000 number.

## A. The order arrives in MES first
1. Open [QO05](dms:QO05). New non-archived orders are synchronized when the overview opens, when the refresh button is used, and every 15 minutes while the overview remains open.
2. Select **Accept from MES** and choose the pending registration by its 2000 number.
3. Check the detected print version, SAP material and MES target quantity. Enter the 9200 number from planning.
4. Accept the order into QA and confirm the displayed information. DMS creates a QA order or links the matching existing order.
5. Complete quality information and tasks in [QO02](dms:QO02), or review the record without editing in [QO03](dms:QO03).

## B. QA receives the 9200 number first
1. Open [QO01](dms:QO01), enter the 9200 order number and load the correct print version.
2. Complete known information and save. An order can be created without an MES link if the 2000 number is not yet available.
3. When the production order becomes available in MES, open [QO05](dms:QO05), select the pending MES registration and enter the same 9200 number. DMS checks the print version and asks for confirmation if the quantities differ.
4. Do not create a second QA order for the same production order.

## Print version and Baan number
MES may use `14393.103.99028`, whereas QA uses `0114393103.99028`. DMS recognizes the corresponding format. Acceptance stops if a print version cannot be resolved uniquely or conflicts with the recorded SAP material. Correct the master data instead of creating a substitute order.

## After creation
- [QO02](dms:QO02) – edit quality information, quality class, dates, notes and tasks.
- [QATASK](dms:QATASK) – monitor print-version and order-specific tasks.
- [QO05](dms:QO05) – view QA status and available MES production status, target, good and scrap quantities.
- [QO06](dms:QO06) – release or block after the required quality checks. MES production status is not quality approval.

## Settings and troubleshooting
Manage master data and print versions in [QA00](dms:QA00) and [QA05](dms:QA05). Maintain lookup values and default order tasks (such as Laborka) in [QASET](dms:QASET).

During an MES outage, existing QA records may remain available, but production data may be stale. Check synchronization messages. If quantities differ or acceptance fails, check the existing link before repeating the action. QA changes and registrations are audited; authorized users can review them in [LOG03](dms:LOG03).

**F1** opens context help for the current transaction when enabled in user settings.
