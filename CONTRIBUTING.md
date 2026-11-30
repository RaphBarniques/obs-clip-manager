# Contributing

Bug reports should include the OBS Studio version, Clip Manager version, Windows version, and relevant OBS log lines from **Help → Log Files**. Do not attach private clips.

Before opening a pull request:

1. build the plugin in Release configuration;
2. verify that the engine starts and stops correctly;
3. test closing and reopening the dock;
4. test trimming and exporting multiple clips;
5. confirm that the server listens only on `127.0.0.1`.

Changes must remain compatible with GPL-2.0 and document every new dependency.
