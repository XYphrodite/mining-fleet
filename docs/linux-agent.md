# Linux agent pilot

This is a pilot, not a production migration guide. Do not remove the Windows node until
the Linux agent, its miners, fleet connection and the backup have been tested on the
target machine. XMRig and SRBMiner need Linux binaries; Windows executables and paths
cannot be reused.

## Prepare

* Preserve the node's `miner.json`, `fleet.json`, lifetime files, API token and
  appsettings securely. These files contain credentials and wallet information.
* Use a dedicated Linux account and an installation directory writable by that account:
  the agent currently stores configuration, logs and lifetime data beside its executable.
  Keep that directory private (for example mode `0700`). Keep a separate backup.
* Use a non-empty fleet token and bind the agent to loopback or a trusted tailnet address.
  Do not expose the control API to the public internet. If binding to an address that is
  not yet present when the service starts, configure systemd ordering appropriately.
* Install and validate compatible AMD GPU compute drivers for the actual Ubuntu version.
  The service user needs access to the relevant `/dev/dri` devices (often the `render`
  group); verify permissions on the target rather than running the entire agent as root.
* Update executable and config paths in `miner.json` to the Linux copies, review proxy
  arguments and set `GpuMiner.RunInInteractiveSession` to false. Do not copy Windows
  device-specific OC arguments blindly. Preserve wanted flags, but start the first pilot
  with autostart disabled so paths and wallets can be checked before mining begins.

The built-in miner installer can select and unpack Linux releases. Check the release
source and package for the target before installing. The CPU and GPU miner API ports
should remain on loopback. `UseSystemd` is already wired in the agent; install the
published Linux build with a service unit only after validating it in the foreground.

## Known limitations

* The new Linux CPU sampler reads `/proc/stat` and subtracts known miner process CPU
  time. It discards samples when miners start or exit to avoid mistaking their CPU use
  for another application's. GPU process usage and per-process VRAM monitoring remain
  Windows-only: GPU pause decisions must not assume these measurements are available.
* CPU hard throttling and CPU reservation are not implemented on Linux. A successful
  CPU load sample does not imply the throttle can apply a limit.
* Agent self-update is disabled on Linux until its release selection, atomic replacement
  and systemd handover are implemented. Deploy updates explicitly using the service
  manager and preserve the private state files.
* The explicit configuration API rejects a failed write. Internal watchdog and pause
  state changes remain best-effort: if the directory becomes unwritable, those changes
  may be lost on restart. If `miner.json` was unreadable or corrupt on startup, the
  agent does not overwrite it; repair the file and restart the agent before changing
  persistent settings.
* Windows session monitoring, desktop pause logic and Windows OC tasks do not carry
  over automatically. AMD GPU temperature, power and fan reporting must be verified
  on the actual hardware. A device error or missing temperature is not proof of safe
  operation.
* A running process is not proof of useful mining: confirm pool connection, hashrate
  and accepted shares for both miners, then verify restart, pause, recovery, fleet
  reachability and lifetime accounting. Test with actual credentials kept private.

The Linux CI workflow runs the sampler regressions. It cannot validate an AMD GPU,
drivers, actual pools, or node-specific credentials.
