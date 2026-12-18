# ASPIRELOC001 hardcoded user-facing text

3 candidate(s) in 2 of 3 C# file(s).

2 not in the baseline; 0 baseline entries can be lowered or removed.

## Not in the baseline

| Location | Sink | Text |
|---|---|---|
| `src/App/X.cs:20` | `Ui.Show(message)` | Hello |
| `src/App/Y.cs:5` | `Ui.Show(message)` | Pipe \| &lt;none&gt; and<br>newline |

## By sink

| Sink | Findings |
|---|---|
| `Ui.Show(message)` | 3 |

## By directory

| Directory | Findings |
|---|---|
| `src/App` | 3 |

## Top files

| File | Findings |
|---|---|
| `src/App/X.cs` | 2 |
| `src/App/Y.cs` | 1 |
