<div align="center">
  <img src="src/Kasmilos.UiAgent/Assets/appicon.png" alt="Kasmilos" width="72" />
  <p><strong><font size="6">Kasmilos</font></strong></p>
  <p>Free, open-source gaming time limiter for Windows</p>
  <p>
    <a href="https://github.com/poseidk/Kasmilos/releases"><strong>Download</strong></a>
    &nbsp;·&nbsp;
    <a href="README.ru.md">Русский</a>
    &nbsp;·&nbsp;
    <a href="https://forms.gle/rHNe7NSMatVCGdoK6">Feedback</a>
    &nbsp;·&nbsp;
    <a href="LICENSE">License</a>
  </p>
</div>

---

Kasmilos is a tool, not a magic fix for your problems. It only helps those who actually want to help themselves. Any system can be bypassed. Use it intentionally.

The core mechanic is built around asymmetric friction. You can tighten your limits immediately, but relaxing them takes a waiting period. This kills impulsive decisions to keep playing - whether it is late at night or when you have real work to get done.

## About v0.9.1 (Experimental)

> [!WARNING]
> This is an experimental build and may contain bugs.
> For now, we do not recommend setting overly long delays for lifting restrictions.
> Game launchers may temporarily be detected as games - a deep rework of the detector is planned for v0.10.0.

- Completely free and local on Windows (64-bit) - no subscriptions, paid features, accounts, cloud, or telemetry.
- Daily gaming time limit, quick lock, recurring schedules, and one-off scheduled blocks.
- A 5-minute window to close an already running game when a lock is activated.
- Two protection modes with asymmetric friction and unlock via CAPTCHA:
  - **Soft** - lets you schedule a temporary protection pause after a waiting period.
  - **Hard** - disables scheduled timer unlocks and keeps protection permanently active to prevent impulsive disabling.
  - **Unlock via CAPTCHA** - after the waiting period, lifting the restriction is confirmed by solving a CAPTCHA.
- Background monitoring with automatic detection of launched games.
- Built-in update system with Ed25519 signature verification (will start delivering updates once the first stable builds are released).

## Installation

Prebuilt binaries are available on the [Releases](https://github.com/poseidk/Kasmilos/releases) page. Services remain stopped right after installation - protection is enabled inside the app.

<details>
<summary>Under the hood</summary>

The desktop window (`Kasmilos.UiAgent`) does not enforce limits or track time on its own - it is just a frontend talking to the backend over Named Pipes. Closing it or killing it in Task Manager does not stop protection.

The actual work runs in two background Windows services: `Kasmilos Core` tracks game processes, timers, and state, while `Kasmilos Watchdog` keeps an eye on `Core` (and vice versa). That is enough to stop you from disabling protection in two clicks on impulse.

All rules, schedules, and stats stay on your disk. The only network request the app ever makes is fetching `manifest.json` from GitHub Releases to check for updates. Both the manifest and the installer are verified with an Ed25519 signature against a public key baked into the binary before anything gets executed.

**Stack and building from source**

Written in C# on .NET 10 with WPF. To build and run tests locally:

```powershell
dotnet build Kasmilos.slnx -c Release
dotnet test Kasmilos.slnx
```

The installer build script is located at `scripts/build-setup.ps1`.

</details>

## Feedback

Found a bug or have an idea for improvement? Let me know via the [Google Form](https://forms.gle/1v7hrL8q2tqTXTPn6).

## License

[GNU GPLv3](LICENSE)
