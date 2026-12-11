# Jellyfin

The **Jellyfin** widget shows your [Jellyfin](https://jellyfin.org) server in three sections, each of which can be hidden:

- **Now playing**: what is playing on the server (at most 6 streams), with its title, the user, the device and the progress.
- **Continue watching**: what one chosen user started, then the next episodes of their series. A series that was started
  is not listed again by its next episode.
- **Latest additions**: the films and episodes added last that this user can see. A series is listed once, with its newest
  episode. The agent looks at the 500 newest films and episodes at most, so after a very large import it can show fewer titles.

It only reads: it has no playback controls, and the agent sends the server nothing but GET requests.

## Set it up

1. In Jellyfin, open **Dashboard › API Keys** and add a key, named PhoneBox for example. You need to be an administrator.
   A Jellyfin key is not limited to reading: whoever has it controls the server, so treat it like a password, and delete
   it there if you stop using the widget.
2. In **Settings › General › Jellyfin**, enter the **Server address** and the **API key**, and press **Connect and load the
   users**. The address is the one you open in a browser, with its port and its path if it has one:
   `http://192.168.1.10:8096`, `https://jellyfin.example.com` or `https://example.com/jellyfin`.
3. Choose the **User** for Continue watching and Latest additions. Now playing needs none.
4. Turn on **Read a Jellyfin server** and save.
5. Add the **Jellyfin** widget to a page (**Web & data**). Its options hide a section and set how many posters Continue
   watching and Latest additions show (8 by default, at most 12); Now playing is not limited by it.

## Which addresses work

- `https://` to any server. The certificate is checked as a browser does, so a self-signed one works only if this computer
  trusts it.
- `http://` only to this computer or a private, link-local or unique local address, since the key could be read on the
  way. A name such as `http://media.home:8096` must resolve to one, which is checked on every connection. Tailscale
  addresses (`100.64.0.0/10`) are not in that list: use https for them.
- A redirect is never followed, because it could take the key to another server. If the widget says the server redirects,
  enter the address it ends up at.

The saved key belongs to the saved address. When you change the address, enter the key again. A key you remove or replace
stays in `config.json.bak` next to the settings until the next save, so to retire one, delete it in Jellyfin.

## When the server is asked

Only while the widget is on the screen of a phone, a tablet or a browser: not for another page, a Smart Stack card that isn't
showing or the night screen. What is playing is read at most every 8 seconds and the two lists at most once a minute,
however many phones look. After a failed read, what failed is asked for again with the next one (lists that were read
are kept for up to a minute); when you change the Jellyfin settings or the sections shown, everything is asked for again. A section that no widget on an
enabled page shows is not asked for.
Posters are kept in memory, so one is fetched again only after it was dropped from there.

## Privacy

The address, the key and the chosen user are stored in `config.json` on this computer. The key is write-only: the settings
page never gets it back. The address, the key and the user's id are never sent to the phone, and
none of these is written to the log. The chosen user's name reaches the phone only as anyone else's does: while they play something.

The phone asks the agent for `/api/jellyfin` and gets the ids, titles, episode numbers, years and progress and, for what is
playing, the user's name, the device's name, the position, the length and whether it is paused: whoever sees the panel sees what others on the server watch. Turn **Show what is
playing now** off if you don't want that. For a poster the phone sends an id from that answer, never an address, and the
agent fetches the picture. See [PRIVACY.md](../PRIVACY.md).
