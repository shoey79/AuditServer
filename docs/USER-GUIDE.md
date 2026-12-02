# Audit Viewer: user guide

How to open the viewer, find audit events, read them and export them. The viewer is read-only: you cannot add, change or delete events.

## 1. Signing in

You do not enter a password; the viewer uses your Windows sign-in.

1. Log on to a domain PC or Remote Desktop session.
2. Open the viewer address your administrator gave you.
3. The page checks your account and opens. Your account name appears top right.

| Message | Meaning | What to do |
| --- | --- | --- |
| Authentication Required | Your browser did not pass your Windows sign-in | Use a domain PC and the correct address; contact the administrator if it continues |
| Access Denied | You are signed in but not in the viewer group | Ask the administrator to add you, then sign out and in again |
| Connection Error | The browser cannot reach the server | Check your network and retry |

No audit data is shown until your access is confirmed. All times are **UTC (GMT+0)**; in UK summer time local time is one hour ahead.

## 2. The screen

| Area | What it does |
| --- | --- |
| Header | Title, Light/Dark button, text **Size** selector, your account name |
| Search Filters (left) | Choose which events to show; **Run Search** and **Clear** |
| Export Results (left) | **CSV** and **JSON** buttons, greyed out until you have searched |
| Counters (top of results) | Number of results, current page, number of pages |
| Results table | One row per event; click a heading to sort, click a row for detail |
| Page bar (bottom) | Prev / Next and page numbers |

On opening, the page searches the last 24 hours. Your theme and text size are remembered while the browser tab stays open.

## 3. Searching

Set filters and select **Run Search**. Filters combine: an event must match all you fill in. Empty boxes are ignored.

| Filter | How it matches |
| --- | --- |
| Event ID (DB) | Exact number |
| Serial (Source) | Exact number |
| Type | Contains the text, any case |
| Initiator | Contains the text |
| Description | Contains the text |
| Metadata | Contains the text |
| Serial Epoch | One run of serial numbers, or all (see section 6) |
| Time Range | Last 24 Hours, Last 7 Days, Last 30 Days or Custom Range |
| Results per page | 50, 100, 250 or 500 |

- **Exact lookups ignore the time range.** Filling in Event ID or Serial searches all dates; a note on the page says so.
- **Custom range:** From and To date and time (UTC). An empty time defaults to 00:00:00 for From and 23:59:59 for To. An empty To searches up to now; an empty From searches back to the start.
- **Clear** empties every filter, resets the range to Last 24 Hours and clears the results.

Tips: start broad and narrow down; search part of an account name; if nothing matches, widen the time range or check spelling.

## 4. Sorting, paging and detail

- Results start sorted by Serial, highest first. Click a column heading (Event ID, Serial, Epoch, Date / Time, Type, Initiator, Description) to sort by it. A new column starts highest-first (▼); click again for lowest-first (▲).
- Sorting by Serial or Epoch groups by epoch first, newest first. To follow events in time order across epochs, sort by Date / Time.
- Use Prev, Next or the page numbers. A new search or sort returns you to page 1.
- Click a row to open its detail underneath; click again to close.

| Detail item | Meaning |
| --- | --- |
| Event ID (DB) | The viewer's own number for the record |
| Serial | The sending device's counter |
| Serial Epoch | Epoch number, with start date and reason |
| Date / Time | When it happened (UTC) |
| Received | When the server received it (UTC) |
| Source IP | Address of the sending device |
| Batch ID | The upload that carried it |
| Metadata | Extra detail, labelled XML, JSON or Text |

## 5. Exporting

1. Run the search you want and check the results.
2. Select **CSV** or **JSON** under Export Results.
3. The browser saves `audit-<date-time>.csv` or `.json` to your Downloads folder.

Both formats contain: EventID, EpochID, Serial, EventTime, Type, Description, Initiator, Metadata, ReceivedAt, SourceIP, BatchID, with times in UTC. CSV opens in Excel.

**An export holds at most 1,000 records**, in your current sort order, however many results the counter shows. For more, narrow the range or filters and export in parts (for example one day at a time). Exports contain audit data: keep them in approved locations and delete copies you no longer need.

## 6. Serial epochs

If the sending device is factory reset its Serial counter starts again, so the same Serial can appear twice. Each run of serial numbers is an **epoch**; old epochs are kept.

- The **Epoch** column shows the run a record belongs to. Hover to see when it started and why.
- The **Serial Epoch** filter defaults to "All (historical + current)". Choose one epoch to see only that run.
- Two records with the same Serial but different epochs are different events.

## 7. Common tasks

| I want to... | Do this |
| --- | --- |
| See what happened in a period | Time Range: Custom Range, enter From and To, Run Search, sort by Date / Time |
| See what a person did | Initiator: part of their account name; choose a range; Run Search; sort by Date / Time |
| Look up one record | Enter its Event ID (or Serial) and leave other filters empty; check the Epoch column if a Serial returns several rows |
| Find one kind of event | Type: the category, for example `login`; optionally add Initiator or Description |
| Search inside the extra detail | Metadata: a word or address; open a row to read it in full |
| Save results for a report | Run the search, check the count is 1,000 or fewer, select CSV, open in Excel |

## 8. Problems

| Problem | Likely cause | What to do |
| --- | --- | --- |
| No records match | Filters too narrow or range too short | Widen the range; remove filters one at a time |
| Recent events missing | Default range is 24 hours, or events have not arrived yet | Use a longer range; report it if they stay missing |
| Same Serial twice | The device was reset (new epoch) | Check the Epoch column |
| Times look an hour out | Times are UTC | Add an hour in UK summer time |
| Export has fewer rows than the counter | 1,000-record limit | Narrow the search and export in parts |
| Access Denied or Authentication Required | Group or sign-in problem | See section 1 |

Contact your administrator with your account name, the time, the filters you used and any message shown.
