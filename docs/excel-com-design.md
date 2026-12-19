# Design note: Excel through COM (not implemented)

Status: design only. Excel is not installed on the development machine, so no spike has been run and nothing here
has been measured. Today Argus reads Excel's grid through UI Automation (`see`, `find`, `table`) and types into it like
a person. This note says what a COM route would add, what it would risk, and the conditions for building it.

## Why COM at all

The UI Automation tree of a worksheet shows the cells on screen. The object model reads and writes any range, exactly,
without scrolling, focus or keystrokes: `Range.Value2` gives the stored values, with dates as serial numbers instead of
formatted text ([Range.Value2](https://learn.microsoft.com/en-us/office/vba/api/excel.range.value2)), and
`Worksheet.UsedRange` bounds a sheet ([UsedRange](https://learn.microsoft.com/en-us/office/vba/api/excel.worksheet.usedrange)).
For "read this sheet" or "fill these 200 cells", that is faster and exact. Microsoft does not document what Excel's
grid exposes through UI Automation beyond naming worksheets as an example of the Table pattern
([control patterns overview](https://learn.microsoft.com/en-us/dotnet/framework/ui-automation/ui-automation-control-patterns-overview)).

## Attaching to the person's Excel

- `Marshal.GetActiveObject` exists only on .NET Framework
  ([API page](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.getactiveobject)).
  On .NET 10 the route is a P/Invoke of `CLSIDFromProgID("Excel.Application")`
  ([doc](https://learn.microsoft.com/en-us/windows/win32/api/combaseapi/nf-combaseapi-clsidfromprogid)) and oleaut32
  `GetActiveObject` ([doc](https://learn.microsoft.com/en-us/windows/win32/api/oleauto/nf-oleauto-getactiveobject)).
  `Marshal.BindToMoniker(path)` still exists on .NET 10 and reaches the instance that has one particular workbook open
  ([doc](https://learn.microsoft.com/en-us/dotnet/api/system.runtime.interopservices.marshal.bindtomoniker?view=net-10.0)).
- Office registers in the Running Object Table only once it loses the focus, and with several Excel instances
  `GetActiveObject` returns the one registered first
  ([Microsoft article](https://learn.microsoft.com/en-us/previous-versions/office/troubleshoot/office-developer/use-visual-c-automate-run-program-instance)).
  Argus must not move the focus to make Excel register: that would be an input side effect the person did not ask
  for. If Excel is not in the table, the call fails with that reason. A workbook path, when the agent knows it, selects
  the instance through `BindToMoniker` instead of guessing.
- Argus would attach only to an Excel that is already running in the person's session. It would not start Excel
  itself: Microsoft does not support Office automation from unattended, non-interactive components
  ([considerations for unattended automation](https://learn.microsoft.com/en-us/office/client-developer/integration/considerations-unattended-automation-office-microsoft-365-for-unattended-rpa)),
  and that is what an Excel started by the `argus --http` sign-in task would be.

## Runtime

- Built-in COM interop and `dynamic` over COM work on .NET 5 and later on Windows
  ([COM interop](https://learn.microsoft.com/en-us/dotnet/standard/native-interop/cominterop),
  [.NET 5 interop improvements](https://devblogs.microsoft.com/dotnet/improvements-in-native-code-interop-in-net-5-0/)).
  The release is self-contained single-file without trimming (`release.ps1`); built-in COM is trim-incompatible and
  unavailable under Native AOT ([trimming](https://learn.microsoft.com/en-us/dotnet/core/deploying/trimming/incompatibilities),
  [Native AOT](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/)), so turning either on later would
  need COM wrappers instead. No new runtime dependency: no interop assembly ships, the object model is late-bound.
- Excel is a single-threaded apartment and does not re-enter; a modal dialog (including one raised by a macro error)
  blocks every automation call (same Microsoft page as above). Every COM call would run on one dedicated STA thread
  with a deadline. A call that misses its deadline is reported as *not known whether it happened* and is never sent
  again by another route (the same rule as any other Argus action).

## Safety rules for an `excel` capability

| Operation | Rule |
|---|---|
| Read a range, list sheets and workbooks | Allowed, through the same app policy as the window (`apps.deny` on `EXCEL.EXE` or a denied title refuses). Bounded size; cell text is untrusted data and goes through the prompt-injection scan like screen text. |
| Write values | An action: input lock, emergency stop check before each batch of cells, audit entry with the range (values redacted like typed text). A workbook the agent did not open is the person's: the first write asks, as `guard.foreign_windows` does for closing a window. |
| `Application.Run` (macros) | Never. It runs arbitrary VBA with the person's rights ([Application.Run](https://learn.microsoft.com/en-us/office/vba/api/excel.application.run)). |
| Save, SaveAs, Close, delete sheets | Asks every time, naming the file. |
| `DisplayAlerts`, `AutomationSecurity`, add-ins, external links, formulas that call out | Not touched; formulas are written as values unless the person approves formula writes. |

## What would need to be true before building it

1. A spike on a machine with Excel: attach with `GetActiveObject` and with `BindToMoniker`, read 10 000 cells, write
   100, measure both against the UI Automation route, and record the timings in `docs/benchmarks/`.
2. A test that shows a modal dialog in Excel during a call and checks that the deadline fires and nothing is retried.
3. The tool shape decided without breaking existing schemas: an optional `source: "excel"` on `table` for reads, and
   a new tool for writes (the protocol test counts tools, so that is a deliberate change).
