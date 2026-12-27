Source-derived example for ShadowMountPlus `1.17beta13b`
([0431fd5](https://github.com/drakmor/ShadowMountPlus/tree/0431fd52a00e66c52c6db898ba1731c31404c1f5)).
This is not a live capture from that build. The timestamps, title and path are example values.

- [`include/sm_paths.h`](https://github.com/drakmor/ShadowMountPlus/blob/0431fd52a00e66c52c6db898ba1731c31404c1f5/include/sm_paths.h#L17-L19) still defines `/data/shadowmount/debug.log`.
- [`src/sm_scan.c`](https://github.com/drakmor/ShadowMountPlus/blob/0431fd52a00e66c52c6db898ba1731c31404c1f5/src/sm_scan.c#L389-L394) logs `  [SKIP] source not stable yet: %s (%s)` for an unstable source.
- [`src/sm_log.c`](https://github.com/drakmor/ShadowMountPlus/blob/0431fd52a00e66c52c6db898ba1731c31404c1f5/src/sm_log.c#L341-L351) still logs `NOTIFY: installed game %s` when the rich install notification succeeds. The [file writer](https://github.com/drakmor/ShadowMountPlus/blob/0431fd52a00e66c52c6db898ba1731c31404c1f5/src/sm_log.c#L280-L288) adds the `[HH:MM:SS] ` prefix.
