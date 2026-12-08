# Better Mobile Experience

![Terraria](https://img.shields.io/badge/Terraria-1.4.5.8.6-green)
![Bunny Loader](https://img.shields.io/badge/Bunny%20Loader-0.5.15-blue)
![Platform](https://img.shields.io/badge/Platform-Android-brightgreen)
![Version](https://img.shields.io/github/v/release/lei1737524550/Better-Mobile-Experience)

**[Download Latest Release](https://github.com/lei1737524550/Better-Mobile-Experience/releases/latest)**

---

## Overview

Better Mobile Experience is a lightweight quality-of-life (QoL) mod for Terraria Mobile, powered by Bunny Loader.

It focuses on improving mobile controls and gameplay experience while preserving vanilla mechanics and progression.

The mod uses Terraria's original Binoculars sprite as its icon.

## Features

### Minecart Misclick Prevention

Prevents accidental minecart activation when tapping nearby minecart tracks while preserving the original mount button functionality.

### Better Quick Buff

- Only consumes favorited buff potions.
- Supports favorited potions stored in the Void Bag.
- The Quick Buff button becomes unavailable when no eligible potions remain.

### Better Zoom

- Extends the world zoom range to 0.5x–2.5x.
- Does not affect UI scaling.
- Preserves the preferred zoom level across world transitions and game restarts.

All features can be enabled or disabled independently.

## Installation

1. Install [Bunny Loader](https://github.com/JonataOliveiraa/Bunny-Loader).
2. Download the `.bl` file from [Releases](https://github.com/lei1737524550/Better-Mobile-Experience/releases/latest).
3. Import the mod into Bunny Loader.
4. Enable the mod and launch Terraria.

## Compatibility

- Platform: Android
- Terraria Mobile: 1.4.5.8.6
- Bunny Loader: 0.5.15

Compatibility with other versions has not been verified.

## Design Philosophy

The goal is not to make Terraria easier, but to reduce unnecessary friction and allow players to spend more time enjoying the game itself.

- Preserve vanilla gameplay and progression.
- Reuse existing game mechanics.
- Minimize performance overhead and file size.
- Avoid unnecessary complexity.

**Improve the experience. Preserve the game.**

## Roadmap

### Remove Safe Area

Asymmetric safe area margins in Terraria Mobile can cause UI elements to shift horizontally when the device is rotated 180 degrees.

This issue appears to have been resolved in Terraria 1.4.6 but remains present in 1.4.5.8.6.

The following video demonstrates the issue that this mod aims to address in a future release:

**[Watch the Safe Area Issue Demonstration](https://github.com/lei1737524550/Better-Mobile-Experience/releases/tag/video)**

I previously implemented a solution through binary patching, which replaces the safe area with the full screen area. However, implementing the same feature through Bunny Loader's C# API has proven more difficult.

A request has already been submitted to the Bunny Loader development team to expose the following method:

`DeviceVPPICalculator.GetSafeArea()`

The feature is currently pending API support and further development.

## Feedback

Bug reports and suggestions are welcome through [GitHub Issues](https://github.com/lei1737524550/Better-Mobile-Experience/issues).

If you enjoy this mod, consider giving the repository a star! ⭐

---

## Author

**Cain**

This is an independent community mod and is not affiliated with Re-Logic, 505 Games, or the Bunny Loader development team.
