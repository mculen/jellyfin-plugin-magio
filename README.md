# Magio GO for Jellyfin

A Jellyfin plugin for [Magio GO](https://www.magiogo.sk) (Slovak Telekom). It adds, without any separate server or playlist:

- **Live TV**: your channels with logos, groups and all audio languages
- **Guide**: past and upcoming programmes, with seasons and episodes, so that series recording works
- **Recording**: Jellyfin's own DVR; recordings are stored on your server
- **Archive**: the last seven days, by channel and day, under *Magio GO Archive*

You need a Magio GO account. This is an unofficial project and is not connected with Slovak Telekom.

> [!WARNING]
> So far this has only been tested against a simulated Magio service, not a real account.

## Install

| Jellyfin | File |
| --- | --- |
| 12.x | `magio-go_<version>_jellyfin-12.zip` |
| 10.11.x | `magio-go_<version>_jellyfin-10.11.zip` |

1. Extract the zip into a new folder `Magio` inside the server's `plugins` folder. That is
   `/var/lib/jellyfin/plugins` on Debian and Ubuntu, `/config/plugins` in the official Docker image, and
   `%ProgramData%\Jellyfin\Server\plugins` on Windows. The Jellyfin user must be able to read and write it.
2. Restart Jellyfin.
3. Open **Dashboard → Plugins → Magio GO**, enter your user name and password, and choose **Save and test**.

The tuner and guide are added to Live TV by themselves. Magio limits how fast the guide can be read, so expect the
first download to take a few minutes. To make it shorter, lower the number of guide days in **Dashboard → DVR**.

If you used `magiogo-iptv-server` before, remove its tuner and guide from Live TV, or every channel will appear twice.

## Good to know

- Every full sign-in registers a device with Magio, and accounts have a device limit. The plugin saves its session and
  renews it, so it normally signs in once. Changing the password, device name or device type signs in again.
- The password is stored in Jellyfin's plugin configuration as plain text, like other Jellyfin plugins do.
- Live TV runs up to about 45 seconds behind the newest picture. In return, playback starts at once and short network
  problems go unnoticed. Recordings therefore start slightly early.
- Viewers of the same channel share one Magio stream. Different channels, and recordings of them, each use another one,
  and Magio may limit how many your account can run at once.

Not supported: recordings stored in Magio's cloud, restarting the programme that is on now, DRM-protected streams, and
the Czech Magio TV service.

## How it works

Magio delivers MPEG-DASH through a CDN that needs cookies and addresses that expire. The plugin gives Jellyfin's FFmpeg
a clean copy of the stream at an address inside the server itself, with the best picture and all audio tracks. When the
CDN rejects an address in the middle of a film, the plugin fetches a new one and playback continues. Those addresses
carry a secret token and only answer requests from the server itself. Video is not re-encoded by the plugin.

## Build

Needs the .NET 10 SDK, and `zip` for packaging.

```sh
dotnet test Jellyfin.Plugin.Magio.Tests
./package.sh
```

## Credits

The Magio GO protocol comes from [cvb941/magiogo-iptv-server](https://github.com/cvb941/magiogo-iptv-server) by Lukas
Kusik and contributors, which builds on Sorien's `plugin.video.iptv.magiogo`. See [THIRD-PARTY-NOTICES](THIRD-PARTY-NOTICES).

Licensed under the [GPL-3.0](LICENSE), like Jellyfin.
