@echo off
"%USERPROFILE%\dev-tools\pgsql\bin\pg_ctl.exe" -D "%USERPROFILE%\dev-tools\pgdata16" stop -m fast
