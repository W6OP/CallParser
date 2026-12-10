# CallParser
Application for parsing Amateur Radio callsigns to determine origin and location.

## Large batches: turn on server garbage collection

`LookUpCall(List<string>)` looks up the calls in parallel, one thread per
processor core. Each lookup creates a few small objects (the hits, their
sets and some strings), so a batch of a million calls creates many millions
of short-lived objects.

By default a .NET Framework desktop program uses *workstation* garbage
collection: one garbage collector shared by the whole process, tuned to keep
a user interface responsive. When it cleans up memory it briefly pauses the
other threads, so the more threads allocate at once, the more they wait on
each other, and adding cores helps little.

*Server* garbage collection gives each core its own memory area and its own
collector thread, so the lookup threads allocate and are cleaned up in
parallel. On a 4-core machine it roughly doubles the speed of large batches:

| 1,000,000 mostly different calls (CallParser 2.2.0.0) | Calls per second |
|---|---|
| Workstation garbage collection (the default) | about 82,000 |
| Server garbage collection | about 140,000 - 170,000 |

The setting belongs to the **program that uses CallParser**, not to the
library: add it to that program's `App.config` (built as `YourProgram.exe.config`
next to the .exe):

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <runtime>
    <gcServer enabled="true"/>
  </runtime>
</configuration>
```

Things to know:

- It uses more memory: the collector lets each core's area grow larger before
  cleaning it up.
- It applies to the whole program, including its user interface. Most
  programs notice no difference there, but test it.
- It makes no difference to single lookups, `LookUpCall(string)`, or to a
  batch whose calls are mostly repeats (those come from the batch cache).
- It needs more than one processor core; on a single core .NET ignores it.
