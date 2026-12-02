# Failback after a factory reset (serial epochs)

## The problem

The sending device numbers its events with a **Serial**. If the device is factory reset (for example after a disaster-recovery failover and failback) its counter restarts at 0 or 1. Because the server skips any Serial it has already stored, every new event would be treated as a duplicate and silently dropped.

## The solution: epochs

An **epoch** is one unbroken run of serial numbers. Duplicate checking applies only **within the current epoch**. Starting a new epoch lets the device begin again at Serial 1, while all earlier events stay in the database and remain searchable. The viewer shows an **Epoch** column and a **Serial Epoch** filter.

Existing data becomes **Epoch 1** when `sql/03_SerialEpochs.sql` is applied.

## When to start a new epoch

Only when a device that reports to this database has been factory reset and its serial counter has restarted. Do **not** start a new epoch for a normal restart or failover where the counter continues.

## Procedure

Run on the audit database that receives events from the reset device:

1. Factory reset and reconfigure the device.
2. In SSMS, or with `sqlcmd`, as an administrator (never as the web application account):

   ```sql
   EXEC [audit].[usp_StartNewSerialEpoch] @Reason = N'Failback - device factory reset';
   ```

3. Let the device send. Events from its new Serial 0 or 1 are accepted into the new epoch.
4. Confirm:

   ```sql
   EXEC [audit].[usp_ListEpochs];
   ```

   The new epoch is marked current. The viewer shows both epochs.

The procedure returns the previous epoch's id, event count and highest serial, and the new epoch id.

## Notes

- **Order does not matter much.** If the device sends before you run the command, those uploads add nothing. If the device repeats its full event list on every upload, anything rejected earlier arrives on the next upload once the epoch exists. If it does not repeat events, run the command **before** the device sends.
- **Running it twice is blocked.** If the current epoch holds no events the procedure stops with error 50002 and changes nothing.
- **Make sure the reset really wipes the device's event log.** If old events were sent again after a new epoch started, they would be stored again in the new epoch.
- **One serial source per database.** Epochs are global to a database. If two devices with independent counters report to the same database, per-source epochs would be needed. The supported layout is one device per audit database.
- **Retention.** The purge task deletes events older than the retention period regardless of epoch. Epoch rows themselves are kept.
- **Permissions.** The web application account cannot run `usp_StartNewSerialEpoch`; it is granted only the insert, search and epoch-list procedures.
- **Do not re-run `01_CreateDatabase.sql`** on a live database after `03_SerialEpochs.sql`; it would restore the older, non-epoch procedures. Run `03` again if you did.
