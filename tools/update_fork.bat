@echo off
setlocal

git checkout beta
if errorlevel 1 exit /b 1

git fetch --no-tags upstream refs/heads/main
if errorlevel 1 exit /b 1

git merge --no-edit FETCH_HEAD
if errorlevel 1 exit /b 1

git push origin HEAD:refs/heads/beta
if errorlevel 1 exit /b 1
