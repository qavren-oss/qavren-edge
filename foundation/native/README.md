# Native build

One shared library per RID, built from the SQLite amalgamation plus the sqlite-vec
amalgamation plus `src/qedge_init.c`.

`versions.json` pins every upstream source by tag and hash. sqlite.org publishes only
SHA3-256, so `fetch-sources.ps1` hashes with python rather than `Get-FileHash`.

| Variant | Target | Extra defines |
|---|---|---|
| plain | `qedge_sqlite3` | — |
| cipher | `qedge_sqlcipher` | `SQLITE_HAS_CODEC`, `SQLCIPHER_CRYPTO_LIBTOMCRYPT`, `CIPHER="AES-256-CBC"`, `LTC_SOURCE`, `LTC_NO_PROTOTYPES` |

`SQLITE_EXTRA_INIT` is owned by `qedge_extra_init`, which chains
`sqlcipher_extra_init` (cipher build only) then registers `sqlite3_vec_init` and the
`qedge_version()` scalar through `sqlite3_auto_extension`. The cipher build also calls
`sqlcipher_extra_init` through `SQLITE_EXTRA_INIT_MUTEXED` so initialization completes
under SQLite's initialization mutex. SQLCipher requires the init and shutdown hooks.

## Local

```powershell
pwsh .\scripts\fetch-sources.ps1
pwsh .\scripts\build-windows.ps1
```

The Windows scripts above build the Windows x64 library. The other hosts use
`scripts/build-linux.sh`, `scripts/build-apple.sh` and `scripts/build-android.sh`,
the same scripts `.github/workflows/native.yml` runs (`BUILD_SHA` defaults to
`local`; each script's positional arguments are in its first lines, and `build-android.sh` needs NDK r28 or newer in `ANDROID_NDK_ROOT`).
