---
name: slices-testing
description: Validate Aspire slice selection, deferred startup, and manual dependency startup in a local AppHost. Use when testing named or tagged slices, slice diagnostics, or the Dashboard's blocker controls.
---

# Test Aspire slices

Use the [source CLI workflow](../run-playground-apphosts/SKILL.md) to set up the
SDK and run against the current checkout. Check `aspire ps` for an existing run
before starting the same AppHost. Use `--isolated` and pass the exact AppHost
path to every command.

## Reproduce a blocked startup

TestShop needs a container runtime. Its `order-worker` slice selects
`orderprocessor` without selecting its RabbitMQ dependency:

```bash
app=playground/TestShop/TestShop.AppHost/TestShop.AppHost.csproj
./run-aspire.sh start --apphost "$app" --slice order-worker --isolated --non-interactive
./run-aspire.sh describe --slices --apphost "$app" --non-interactive
./run-aspire.sh describe orderprocessor --format json --apphost "$app" --non-interactive
```

Wait for `orderprocessor` to report `Waiting` and `messaging` as its
`not-in-slice` blocker. Unrelated workloads should remain `NotStarted`. In the
Dashboard, confirm that **Show hidden resources** reveals `messaging`, then open
`orderprocessor` and start `messaging` from **Blocked by**. To test the CLI
instead, run `./run-aspire.sh resource messaging start --apphost "$app" --non-interactive`.

```bash
./run-aspire.sh wait orderprocessor --status up --timeout 120 --apphost "$app" --non-interactive
./run-aspire.sh describe orderprocessor --format json --apphost "$app" --non-interactive
./run-aspire.sh stop --apphost "$app" --non-interactive
```

Confirm the blocker is gone from the live resource, while `describe --slices`
still reports the initial startup decision. For tag coverage, start a separate
run with `--slice-tag backend` and check that `catalog`, `basket`, and `orders`
are all selected. For the control run, omit the selector and use the unfiltered
`https` launch profile.

See [Slices](../../../docs/slices.md) for the selection and dependency rules.
