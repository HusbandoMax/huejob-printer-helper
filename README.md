# HueJob printer helper

A small Windows program that watches Bambu Lab printers on your home network for
colour-layered prints made in HueJob (a fork of [Kromacut](https://github.com/vycdev/Kromacut)),
and tells you which spools to swap at each pause.

**Download:** the latest `HueJobPrinterHelper.exe` is on the
[Releases](../../releases/latest) page. Nothing to install: it needs only the .NET
Framework 4 that Windows 10 and 11 already have.

## What it does

- **Watches your printers** the way Bambu Studio does on a home network: MQTT over TLS
  on port 8883, with each printer's LAN access code.
- **Reads the print's swap sheet** from the print file on the printer (its file access,
  FTPS on port 990, the same access code). HueJob writes the sheet into the project's
  process notes, and Bambu Studio copies it into the sliced file.
- **Checks the AMS**: every slot, named as sold ("PLA Basic - Pink"), against what the
  sheet wants before printing and after each pause.
- **Pauses before the first layer** until you confirm the spools, and **resumes** when you
  do; optionally by itself, after a short countdown, when every slot matches.
- **Sounds the alarm** on this PC at each swap, on a problem, and when a print finishes.
- **Optionally tells HueJob** what the printers are doing, so its Printer panel can show
  it from anywhere, with a key you get from that panel. "Only on this PC" sends nothing.

Nothing on your network is opened to the internet. Access codes and the HueJob key stay
on your PC, encrypted for your Windows user, in `%APPDATA%\HueJobPrinterHelper`.

## Windows Defender

The helper is not code-signed, so Windows Defender sometimes deletes a new download of it
as `Trojan:Win32/Sabsik.FL.A!ml`. That is a machine-learning guess about an unknown,
unsigned program that talks to devices on the network, not a known virus: builds of the
same code have passed and failed by chance. The whole source is here.

## Building it yourself

`build.cmd` builds `bin\HueJobPrinterHelper.exe` with the C# compiler that comes with
Windows. `build.cmd listen` builds one that never pauses or resumes a printer.

The source of truth is HueJob's own repository; this one carries the helper for
download.
