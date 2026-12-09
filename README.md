# Relaxed Quota

Company buying rate always 100%, no quota, no deadline, free travel.

- The deadline monitor shows the day of the save and the quota monitor shows the group credits.
- Routing to a moon costs nothing. The moons list still shows the normal prices.
- The host needs the mod. Other players should have it too, or their monitors show the game's own numbers
  and they pay for routes they confirm.
- Challenge moons are left alone.

## Config

`BepInEx/config/relaxedquota.cfg`:

```
[General]
BuyingRate = 1           # 1 = 100%
FreezeDeadline = true
DeadlineDays = 3
QuotaRequirement = 0     # -1 = the game's own quota
FreeTravel = true
[Monitors]
DeadlineMonitorText = DAY\n{day}
QuotaMonitorText = CREDITS\n{credits}
HideDaysLeftPopup = true
```

In the monitor texts `{day}` is the current day of the save, `{credits}` the group credits and `\n` a new line.
An empty text keeps the game's own.

## Building

Needs the .NET SDK. BepInEx and the game libraries come from NuGet.

```
./build.ps1
```

The Thunderstore package is written to `dist/`.

## License

MIT
