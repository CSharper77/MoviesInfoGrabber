@echo off
setlocal EnableDelayedExpansion

REM Always run from the repository root directory where this script resides
cd /d "%~dp0"

set "IMAGE_NAME=abuouday/movieinfograbber"
set "IMAGE_TAG=latest"
set "FULL_IMAGE=%IMAGE_NAME%:%IMAGE_TAG%"

echo ============================================================================
echo  MovieInfo Docker Build ^& Publish to Docker Hub
echo  Target Image: %FULL_IMAGE%
echo ============================================================================
echo.

REM 1. Verify Docker CLI is available and daemon is running
where docker >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Docker CLI was not found in PATH. Install Docker Desktop first.
    pause
    exit /b 1
)

docker info >nul 2>&1
if errorlevel 1 (
    echo [ERROR] Docker daemon is not running. Start Docker Desktop and try again.
    pause
    exit /b 1
)

REM 2. Build Docker image tagged as latest
echo [1/2] Building Docker image %FULL_IMAGE% ...
docker build --pull -t "%FULL_IMAGE%" .
if errorlevel 1 (
    echo.
    echo [ERROR] Docker build failed.
    pause
    exit /b 1
)

REM 3. Push to Docker Hub (assumes already logged in via docker login)
echo.
echo [2/2] Pushing %FULL_IMAGE% to Docker Hub...
docker push "%FULL_IMAGE%"
if errorlevel 1 (
    echo.
    echo [ERROR] Docker push failed. Make sure you are logged in with "docker login".
    pause
    exit /b 1
)

echo.
echo ============================================================================
echo  SUCCESS! Published to Docker Hub: %FULL_IMAGE%
echo ============================================================================
pause
exit /b 0
