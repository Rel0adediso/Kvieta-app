# Kvieta usage and recovery guide

> The current Windows x64 release is **Kvieta v1.0.1**. The community Setup is Authenticode-unsigned. Verify the download with its SHA-256 file.

## Interface and quick guide

The guided tour opens automatically the first time you open Control Center. It highlights
controls and visits Today, Plan when available, Applications, History and Settings.
Use **Esc** or **Skip tutorial** in the top right to dismiss it; **?** or **F1** reopens it.
Cancelling post-install phone pairing dismisses the
automatic offer for future launches; connect your phone later in Settings.
Connecting a phone does not invalidate recovery codes.
Under **Settings → Appearance and general → Text and interface size**, choose 100%, 110%, 125%,
or 150%. The preference stays on this device. **Ctrl + / Ctrl -** changes the
size; **Ctrl 0** resets it. The sidebar scales too, and cards reflow vertically in narrow
windows. Protection, privacy and maintenance settings have separate expandable sections.

Type plan times directly, such as 09:30, or choose them with the arrow.
Add multiple .exe files at once, choose their rules, and press **Save**.
Flexible Personal mode applies changes without a delay and hides **Request time**.
Choose Balanced or Protected for a weekly plan.

History keeps daily records visible and puts additional metrics under **Rhythm · trends
and goals**. **Start protection service** starts a stopped Windows Guardian service;
start a focus session from Today.

## Installation and update

1. Download the Setup for Windows Installer version 7.0.2 from the official release page. [Kvieta v1.0.1](https://github.com/Rel0adediso/Kvieta-app/releases/tag/v1.0.1)
2. Open `Kvieta-Setup-<version>.exe` and select English or Turkish.
3. On a clean install, the wizard asks for the usage mode, protection level, device name, daily limit, Windows startup, and desktop shortcut preferences.
4. If Kvieta is already installed, setup opens the **Update/Repair** screen directly. A newer package upgrades, the same version offers repair, and an older package is blocked from downgrading the installation.
5. Administrator approval is requested only when Windows Installer needs it. New first-use settings are not saved if installation fails.
6. After updating, pair existing manager phones again to use the new encrypted connection.

Kvieta is installed under `C:\Program Files\Kvieta` by default. User settings and history are stored under `%LOCALAPPDATA%\Kvieta`; protected policy and Guardian state are stored under `%ProgramData%\Kvieta`. Update and repair are designed to preserve these areas.

- **First upgrade to V1.** Run the new Setup over your existing Alpha or 7.0.0 preview installation and choose the update option.
- **Desktop-only updates.** Kvieta verifies the signed update metadata and prepares the package in the background. A ready update installs on the next normal launch. Control Center displays **Kvieta updated** and **What’s new** afterward.
- **Guardian updates.** Control Center displays **Guardian update available**. Open the linked official release page, download Setup and run the guided update.

## First-use modes

- **Insights:** Measures configured application usage on the device without restrictions.
- **Personal:** Applies schedules and limits as a personal routine. Flexible remains user-controlled; Balanced maintains a session surface during an active time window.
- **Family:** Intended for a family member's standard Windows account managed through a separate administrator account. An administrator PIN and Guardian protect policy.

In Personal mode, **Quick focus** starts a 25, 50, or 90-minute session from Today or the tray menu. Today also accepts a custom duration and can repeat the last focus duration, stored only in a separate local preference file. The focus target never extends the daily limit or the allowed schedule.

Today emphasizes remaining time, measured usage, the change from yesterday and the next plan.
Most-used applications are on the Applications page, alongside today's usage grouped by
application name into browsers, communication, productivity, entertainment and other apps.
Insights mode can view usage here without rule editing. Empty and first-day states do not invent comparisons.

For a measured application, **Create rule** offers a daily limit, availability only inside the plan, blocking during focus, unrestricted use, or a permanent block without opening a file picker. Because usage history deliberately stores the executable name rather than its full path, an application that has no existing rule must be running while its first rule is created. Changes take effect after **Save** and continue to follow Personal/Family approval rules.

At 15, 5, and 1 minute remaining, the session surface offers a calm wrap-up card: confirm that work is saved, take a controlled break, request more time when the mode permits it, or open Control Center to plan tomorrow.

**Rhythm Streak** rewards one meaningful daily outcome: reviewing the daily summary in Insights, completing a focus session in Flexible Personal, or keeping the daily balance in planned Personal and Family use. Rest days do not break or advance the streak. Every seven successful days earns one of up to two Rhythm Protectors, and milestones appear at 3, 7, 14, 30, 50, and 100 days. Approved temporary allowances and recovery days do not consume a Protector or break the streak. The weekly summary includes focus time and rising/falling application trends. Its optional 1200×630 share card is generated locally and excludes application names. Suggestions can be applied, hidden permanently on the device, or postponed until the next day.

During setup, five editable intent templates provide a useful starting point: See my usage, Focus, Gaming routine, Wind down, and Family routine. A template selects the matching usage mode and, when relevant, fills a weekly schedule that can still be changed before installation.

In Family mode, an administrator can grant extra time with the existing PIN-protected action while a session is active or paused; waiting for the daily limit to expire is not required.

Review the weekly schedule, daily limit, and application rules, then select **Save**. For protected use, store the administrator PIN and one-time recovery codes securely and separately.

## Application behaviors

- **Always blocked:** Terminates the identified application and related child processes when found running.
- **Timed:** Counts daily use and closes the application when its configured limit is reached.
- **Unlimited:** Does not block; when local measurement is enabled, usage can still appear for awareness.
- **Remove:** Removes only the Kvieta rule; it does not uninstall the program from Windows.

### Short-video protection

Enable **Short-form video protection** in the Web Guard settings to limit supported YouTube Shorts, Instagram Reels, Facebook Reels and TikTok pages. Save the setting and restart open browsers. Check browser compatibility if a page continues to load.

### Phone pairing and Family policy

Pair a compatible Kvieta Mobil build from the phone hub in Control Center. Review the permissions before approving the pairing. New Family policy commands require the updated [authorization protocol](mobile-parent-policy-v1.md). You can revoke a paired phone from the hub.

## System Health and Recovery Center

The system health section under Settings reports application, installer, Guardian, and local-data status separately.

- **Confirm clock:** Clears a clock warning after Windows administrator approval; it does not change the system clock.
- **Restore settings:** Restores the last validated settings snapshot without deleting usage history.
- **Repair installation:** Uses the saved installer source when available and asks for Windows administrator approval. Schedules, PIN state and history are preserved.
- **Diagnostic report:** Exports JSON that excludes PINs, recovery codes, window titles, and content.

If Guardian is missing or unhealthy, approve repair as a Windows administrator. If repair still fails, note the error code and check `%ProgramData%\Kvieta\SetupLogs` before filing a report. Review the diagnostic files before sharing them.

## My data

Open **Settings > Privacy and data > My data** to see the local categories,
retention period, available date range, and whether an export includes application
names. JSON and CSV exports are created only after you choose a destination; an
existing file requires overwrite confirmation. Exports exclude PINs, recovery
codes, keys, focus intentions, and diagnostics.

Deletion has three explicit scopes: detailed usage while retaining the compact
Rhythm summary, only the Rhythm Streak/Protectors while retaining raw usage, or
all usage and rhythm data. Every scope requires confirmation. None removes plans,
application rules, PIN state, security identity, or Guardian protection.

Time warnings, focus results, rhythm celebrations, and suggestions are prioritized
and deduplicated. Expired notices are discarded after sleep/restart, low-priority
notices do not steal focus from PIN dialogs, and the current required action remains
available on Today or the session surface.

## Uninstall

Use **Settings > Uninstall Kvieta** inside the app, or select Kvieta from Windows **Installed apps**. Windows Installer may request administrator approval.

Local settings and history are intended to survive uninstall, reinstall, and upgrade. Export anything you need before removing local data manually; data cleanup remains a separate, deliberate action during alpha.

## Known limitations

- Protected use targets a standard Windows account managed by a separate administrator; it does not promise absolute protection against a Windows administrator or physical disk access.
- Multi-monitor, mixed-DPI, sleep/hibernate, and the complete installer lifecycle still await final V1 matrix validation.
- The alpha test installer is unsigned and may trigger a Windows SmartScreen warning.

See [SECURITY.md](SECURITY.md) for the security boundary and [Support](../.github/SUPPORT.md) for help and reporting paths.
