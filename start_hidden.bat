@echo off
rem Starts rdp_paste.py in the background without a console window.
rem To stop it: Task Manager -> "pythonw.exe" -> End task.
start "" pythonw "%~dp0rdp_paste.py" --hotkey ctrl+shift+v
