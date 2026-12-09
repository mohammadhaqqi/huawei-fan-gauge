# Huawei Fan Gauge

A small Windows desktop widget that shows CPU temperature and fan speed on Huawei MateBook laptops, drawn as car-style dials.

![The two dials, shown with sample values](screenshot.png)

## Features

- CPU temperature in °C
- Both fans on one dial, each with its own needle, as a percentage of top speed
- Transparent, borderless window: only the dials are visible
- Tray icon that shows the live CPU temperature
- Resizable from 32 px up; below 100 px it switches to a simpler layout with large numbers
- Remembers its size and position

## Requirements

- Windows 10 or 11 with .NET Framework 4.x (included with Windows)
- A Huawei laptop whose firmware provides the `OemWMIMethod` WMI class
- Administrator rights, which the firmware interface requires

Tested only on a MateBook KLVD-WXX9 (Core i5-1135G7). Other models may not work.

## Build

Run `build.bat`. It uses the C# compiler that ships with Windows, so there is nothing to install.

## Usage

| Action | How |
|---|---|
| Move | Drag a dial |
| Resize | Mouse wheel, or right-click > Size |
| Hide to tray | Double-click a dial |
| Show again | Click the tray icon |
| Exit | Right-click > Exit |

## How it works

The program calls the `OemWMIfun` method in `root\wmi` with two commands that only read:

| Command | Firmware method | Returns |
|---|---|---|
| `0x0202` | `GTMP` | CPU temperature |
| `0x0802` | `GFNS` | Fan speed in RPM |

It never changes fan speed or any other setting.

The firmware does not report a top fan speed. The 100% marks (5158 and 5586 RPM) are the highest speeds measured on the test laptop under full CPU load. If a fan runs faster, the program raises its limit and saves it in `fan-max.txt`. On a model with slower fans, change `Measured` in `FanSpeed.cs`.
