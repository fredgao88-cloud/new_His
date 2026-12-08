@echo off
"%USERPROFILE%\dev-tools\pgsql\bin\pg_ctl.exe" -D "%USERPROFILE%\dev-tools\pgdata16" -l "%USERPROFILE%\dev-tools\pg16.log" -o "-p 5432" start
