# Less time for test runs

Status: proposal of 2027-01-02, nothing is built. No test is removed by it.

## Recommendation

1. Change how agents run tests, now and without code: one full run for each finished step instead of one for each agent.
2. Make the 50 slowest map script tests cheaper. They are 2 % of the script tests and half of their time.
3. Try the map script tests in Node instead of Jint, with two classes first. Decide after the measurement.

## What was measured

The work on `single-view` from 2027-01-01 09:54 to 2027-01-02 04:42. Source: the result lines of `dotnet test` in the session logs. Builds, screen checks and runs whose result went only into a file are not in it, so the real total is higher.

- 510 runs, 10.7 hours added up, about 7.6 hours on the clock.
- 138 runs had 500 tests or more. They took 8.3 of the 10.7 hours.
- App runs with 2,800 tests or more: 48 runs, 5.4 hours, half of everything. Most of them held the map tests.
- App runs with 2,800 to 3,300 tests took between 92 and 1,045 seconds. Their content was not always the same, so load is only a part of the difference. The computer has 12 logical cores and 16 GB, and up to 10 other runs overlapped.

Where the time of the App tests goes, in CI run 1834 (13,319 tests, 634 seconds on the clock):

| Part | Test seconds | Share |
|---|---|---|
| Map script tests (2,179) | 1,956 | 80 % |
| All other App tests (11,140) | 485 | 20 % |

The time of the map script tests is in few of them:

| Slowest script tests | Share of the script time |
|---|---|
| 10 | 33 % |
| 50 | 51 % |
| 200 | 76 % |

One theory with four cases, `What_was_in_the_way_of_a_name_leaves_room_for_it_when_it_goes`, takes 380 seconds. Each case plays 72 seconds of map time at six zoom levels.

The Worker tests took 152 seconds in the same CI run and are not the problem there. On the busy computer they took 702 seconds.

## Why it is slow

- **The script tests run in Jint.** It is a JavaScript interpreter in .NET. Long simulations of the map (frames, names, layouts) are pure calculation, and an interpreter is slow at that.
- **Each test reads and parses the map scripts again.** `ActivityScripts` makes a new engine and runs three script files for each test.
- **Several agents ran large sets at the same time.** Each one waited for the others, and some tests failed only because of the load. Each such failure cost an investigation and another run.
- **The Slow tests ran too early.** The `workspace-tests` skill says: areas without `Slow` after a step, a Slow class only when its code changed. The orders to the agents asked for whole areas instead.

## Part 1: how agents run tests

No code is needed. This belongs in the `workspace-tests` skill and in the orders to agents.

1. **An agent runs the classes of its change.** At the end of its package it runs its areas without `Slow`, and the Slow classes whose code it changed.
2. **The lead runs the full set once**, on the joined state, before the commit of the step. Packages are collected first.
3. **One large run at a time on one computer.** A small script `dev/Run-Tests.ps1` can hold a lock, so that a second large run waits. Small runs (one class) need no lock.
4. **Build once.** The parts of one full run use the same build with `--no-build`.
5. **A review comes before the full run**, so that its corrections are in the same run.
6. **CI does the second full run.** When a push is allowed, the same full set is not repeated on the computer for an unchanged state.

Full runs stay required: before the last commit of a step, and in CI for each pull request.

## Part 2: the slowest tests

Go through the 50 slowest script tests. For each one:

- Keep what it proves, and make the map or the played time smaller until it just still proves it.
- Check it against the old fault: break the code on purpose, and the test must be red.
- When several cases prove the same path, keep one long case and make the others short.
- When only a limit is tested, count statements or steps instead of playing minutes.

Also parse each script file once for all tests (`Engine.PrepareScript`) and give the parsed script to each engine. The tests stay separate, because each one still has its own engine.

## Part 3: Node instead of Jint

Node compiles JavaScript, so long calculations should be many times faster. That is an expectation, not a measurement. CI already runs the JavaScript tests of the dependency explorer outside .NET.

Trial: move `ActivitySceneScriptTests` and `ActivityLayoutScriptTests`, 882 of the 1,956 seconds. Compare time and results with Jint.

Go on only when the trial is at least five times faster and all results are the same. The cost is a second kind of test in this area, and Node on each developer computer.

## What it can save

These are estimates from the numbers above.

| Part | Effect | Work |
|---|---|---|
| 1 | 3 to 4 of the 10.7 hours in a session like this one | Small |
| 2 | About 900 of the 2,441 App test seconds in CI, when the 50 slowest tests take a tenth of their time | Medium |
| 3 | Most of the remaining script time, if the trial confirms it | Large |

The effects overlap, so they cannot be added up.

## How to check it

- Measure before and after on a quiet computer: three runs of `Activity`, and use the middle one.
- Compare the `test-results.trx` files of two CI runs: the same number of tests, and the time of the slowest 50.
- Count the faults that only CI found. When that number grows, part 1 leaves out too much.

## Decisions needed

1. Is part 1 the rule for agents from now on? Recommended: yes.
2. Is part 2 its own work item after `single-view` is merged? Recommended: yes.
3. May the map script tests need Node on a developer computer? This decides whether the trial of part 3 is useful.
