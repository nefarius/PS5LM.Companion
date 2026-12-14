Raw MLSD bodies captured from `nefarius/ftpsrv` `v0.22-nefarius.2` on the test console on 2026-12-14 (banner `Version: v0.22-nefarius.2 (built Dec 14 2026 03:22:10)`), captured directly from the passive-mode FTP data stream (`retrbinary`).
`mlsd-shadowmount.txt` is `CWD /data/shadowmount` then `MLSD` with no path.
`mlsd-empty.txt` is `CWD /data/OnionHEN/games` then `MLSD`: only `.` and `..`.
`mlsd-ignored-path.txt` is `CWD /` then `MLSD /data/shadowmount`: ftpsrv ignores the path argument and lists the working directory (the root). Control replies observed alongside these: `150 Opening data transfer`, `226 Transfer complete`, and `226 File deleted` for `DELE`.
