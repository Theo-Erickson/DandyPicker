@echo off
title Session Carry-over
python "%~dp0carryover.py" %*
if errorlevel 1 pause
