# Makerland Manager

## Hyper-V hosts: leave no trace

- Every command sent to a host is self-contained: it carries all the code it needs and runs in a local scope of one
  PowerShell session. It never relies on, or leaves behind, state from an earlier command in that session (functions,
  variables, preferences, imported modules).
- Nothing persists on a host except the objects a command exists to change, such as a VM, its disk and its folder:
  no installed modules or agents, temp files, scheduled tasks, services, registry or environment changes.
- A command reads by CIM/WMI or the Hyper-V module in memory. Results come back as one JSON string.

## The app is native and multi-window

- The app is one process that can have several windows, quits as a whole, and on macOS stays running with no window
  open. Nothing that outlives a window belongs to a window.
- App-wide state (host sessions, the inventory snapshot, jobs, settings) lives in app-level services built once in the
  composition root (`AppServices`). Windows and their view models get those services and hold only view state:
  selection, filters, form input.
- Host interaction stays behind the Core interfaces (`IInventorySource`, `IPlacementSource`, `IDeployer` and the
  ones that follow). The app and `mm` depend on those, never on PowerShell, sessions or `HyperVInventory`; only the
  composition roots (`AppServices`, the `mm` commands) choose implementations.

## Design

- State that several readers share is an immutable snapshot, replaced whole. Publishers raise a change event after
  the swap; nothing mutates a snapshot in place.
- Concurrent requests for the same read share one in-flight task. Every async API takes a `CancellationToken` and
  passes it on.
- Host calls run off the UI thread. View models touch Avalonia objects and observable collections only on the UI
  thread, and marshal events from services onto it.
- Whoever creates a disposable owns it: the app's services are disposed when the app shuts down, a command's when
  the command ends. No static mutable state.
- One host failing degrades the view (that host shows as offline with its error); it doesn't fail the whole read.
