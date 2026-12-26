using System;
using System.Drawing;
using System.IO;
using System.Numerics;
using System.Threading;
using CS2GameHelper.Core;
using CS2GameHelper.Core.Data;
using CS2GameHelper.Data.Entity;
using CS2GameHelper.Data.Game;
using CS2GameHelper.Features.Aiming;
using CS2GameHelper.Graphics;
using CS2GameHelper.Utils;
using Point = System.Drawing.Point;
using Keys = CS2GameHelper.Utils.Keys;

namespace CS2GameHelper.Features
{
    public enum AimBotState { Up, DownSuppressed, Down }

    public record AimTargetResult(bool Found, Vector3 TargetPosition, Vector2 AimAngles, float Distance, int TargetId, Vector3 TargetVelocity);

    public class AimBot : ThreadedServiceBase
    {
        private const int SuppressMs = 200;
        private const int UserMouseDeltaResetMs = 50;
        private const int AimEventWindowMs = 1000;
        private const int ConfigReloadCheckMs = 500;
        private const string ConfigFilePath = "config.json";

        private readonly ConfigManager _config = ConfigManager.Load();
        private readonly object _stateLock = new();
        private readonly Random _humanizationRandom;
        private DateTime _lastConsumedMouseMoveTime = DateTime.MinValue;
        private DateTime _lastConfigWriteUtc = DateTime.MinValue;
        private DateTime _lastConfigCheckUtc = DateTime.MinValue;

        // Кэшированные параметры настройки (читаются через _config.AimBotTuning).
        private readonly double _humanReactThreshold;
        private readonly double _humanEaseDistancePixels;
        private readonly double _humanMinimumGain;
        private readonly int _lockJitterStartMs;
        private readonly int _lockJitterStrongMs;
        private readonly int _minShootIntervalMs;
        private readonly int _aimUpdateIntervalMs;
        private readonly double _aimBotSmoothing;

        private static double _anglePerPixelHorizontal = 1;
        private static double _anglePerPixelVertical = 1;

        public static volatile bool LastAimFound;
        public static volatile bool IsCalibrated;

        private readonly CompositeAimProvider _correctionProvider;
        private readonly TargetSelector _targetSelector;
        private readonly UserInputHandler _inputHandler;

        private AimBotState _currentState = AimBotState.Up;
        private double _aiAggressiveness = 1.0;
        private int _aimSuccessCount, _aimTotalCount;
        private double _dynamicFov = GraphicsMath.DegreeToRadian(15f);
        private double _dynamicSmoothing;
        private DateTime _lastAimEvent = DateTime.MinValue;
        private DateTime _lastAiUpdate = DateTime.MinValue;
        private DateTime _lastSuppressed = DateTime.MinValue;
        private int _activeTargetId = -1;
        private DateTime _lastTargetLockTime = DateTime.MinValue;
        private double _userMoveAvg, _userMoveSum;
        private int _userMoveCount;
        private DateTime _lastShotTime = DateTime.MinValue;
        private bool _isCalibrated;
        private DateTime _lastCalibrateAttempt = DateTime.MinValue;
        private const int CalibrateRetryMs = 3000;

        // Контекст прицеливания (для расчёта deltaTime/accel и ConfirmHit).
        private DateTime _lastFrameTime = DateTime.MinValue;
        private Vector3 _lastTargetVelocity = Vector3.Zero;
        private int _lastTargetIdForAccel = -1;
        private float _aimBotLastDamage;

        // Последняя применённая коррекция: на следующем кадре измеряем фактическую
        // угловую ошибку от новой AimDirection и только её отдаём на обучение.
        private bool _hasPendingOutcome;
        private AimContext _pendingOutcomeCtx;
        private Vector3 _pendingDesiredDirection;
        private Vector3 _pendingAimDirectionBefore;

        public AimBot(GameProcess gameProcess, GameData gameData, UserInputHandler inputHandler)
        {
            GameProcess = gameProcess;
            GameData = gameData;
            _inputHandler = inputHandler; // ← используем внешний handler

            var tuning = _config.AimBotTuning ?? new ConfigManager.AimBotTuningConfig();
            _humanReactThreshold = tuning.HumanReactThreshold;
            _humanEaseDistancePixels = tuning.HumanEaseDistancePixels;
            _humanMinimumGain = tuning.HumanMinimumGain;
            _lockJitterStartMs = tuning.LockJitterStartMs;
            _lockJitterStrongMs = tuning.LockJitterStrongMs;
            _minShootIntervalMs = tuning.MinShootIntervalMs;
            _aimUpdateIntervalMs = tuning.AimUpdateIntervalMs;
            _aimBotSmoothing = tuning.AimSmoothing;
            _dynamicSmoothing = _aimBotSmoothing;
            _humanizationRandom = tuning.HumanizationSeed > 0
                ? new Random(tuning.HumanizationSeed)
                : new Random();

            _correctionProvider = new CompositeAimProvider();
            _targetSelector = new TargetSelector();
            _lastConfigWriteUtc = TryGetConfigWriteUtc();
            Console.WriteLine("[AimBot] Initialized with composite correction and shared input handler.");
        }

        protected override string ThreadName => nameof(AimBot);
        public GameProcess? GameProcess { get; set; }
        public GameData? GameData { get; set; }

        public override void Dispose()
        {
            _correctionProvider.Save();
            _correctionProvider.Dispose();
            // NOTE: _inputHandler is shared (owned by Program). Do NOT dispose it here,
            // otherwise hooks are unhooked while other features still need them and
            // Program.Dispose triggers a redundant unhook/finalizer pass.
            base.Dispose();
        }

        // Меню меняет свой экземпляр ConfigManager и сохраняет config.json, а у AimBot
        // своя копия — поэтому следим за файлом и подхватываем изменения (ключ, авто-стрельба).
        private void ReloadConfigIfChanged()
        {
            var now = DateTime.UtcNow;
            if ((now - _lastConfigCheckUtc).TotalMilliseconds < ConfigReloadCheckMs) return;
            _lastConfigCheckUtc = now;

            var writeTime = TryGetConfigWriteUtc();
            if (writeTime == DateTime.MinValue || writeTime == _lastConfigWriteUtc) return;
            _lastConfigWriteUtc = writeTime;
            _config.ReloadInPlace();
        }

        private static DateTime TryGetConfigWriteUtc()
        {
            try
            {
                return File.Exists(ConfigFilePath) ? File.GetLastWriteTimeUtc(ConfigFilePath) : DateTime.MinValue;
            }
            catch
            {
                return DateTime.MinValue;
            }
        }

        // Используем UserInputHandler для проверки хоткея (читаем из _config напрямую —
        // чтобы изменение AimBotKey через меню применялось без перезапуска).
        private bool IsHotKeyDown()
        {
            var key = _config.AimBotKey;
            if (key == Keys.LButton) return _inputHandler.IsLeftMouseDown;
            if (key == Keys.RButton) return _inputHandler.IsRightMouseDown;
            return _inputHandler.IsKeyDown(key);
        }

        private static bool TryMouseMoveNew(Point aimPixels)
        {
            if (aimPixels.X == 0 && aimPixels.Y == 0) return false;
            if (Math.Abs(aimPixels.X) > 100 || Math.Abs(aimPixels.Y) > 100) return false;
            Utility.WindMouseMove(aimPixels.X, aimPixels.Y, G_0: 9.0, W_0: 3.0, M_0: 15.0, D_0: 12.0);
            return true;
        }

        protected override void FrameAction()
        {
            ReloadConfigIfChanged();
            if (!_config.AimBot)
            {
                LastAimFound = false;
                return;
            }

            bool isManualMode = IsHotKeyDown();
            bool isAutoMode = _config.AimBotAutoShoot;

            if (!isManualMode && !isAutoMode) return;

            try
            {
                if (GameProcess == null || !GameProcess.IsValid || GameData?.Player == null || !GameData.Player.IsAlive())
                    return;

                ResolvePendingOutcome();

                // LastMouseDelta в UserInputHandler не сбрасывается после движения,
                // поэтому учитываем только свежее (ещё не обработанное) событие мыши.
                var userMoveLen = 0.0;
                var lastMouseMoveTime = _inputHandler.LastMouseMoveTime;
                if (lastMouseMoveTime != DateTime.MinValue && lastMouseMoveTime > _lastConsumedMouseMoveTime)
                {
                    _lastConsumedMouseMoveTime = lastMouseMoveTime;
                    userMoveLen = Math.Sqrt(_inputHandler.LastMouseDelta.X * (double)_inputHandler.LastMouseDelta.X + _inputHandler.LastMouseDelta.Y * (double)_inputHandler.LastMouseDelta.Y);
                }
                if (userMoveLen > _humanReactThreshold) _lastSuppressed = DateTime.Now;
                if ((DateTime.Now - _lastSuppressed).TotalMilliseconds < SuppressMs) return;

                if ((DateTime.Now - _lastAiUpdate).TotalMilliseconds > _aimUpdateIntervalMs && _userMoveCount > 0)
                {
                    _userMoveAvg = _userMoveSum / _userMoveCount;
                    _aiAggressiveness = 1.0 - Math.Min(_userMoveAvg / 20.0, 0.7);
                    _userMoveSum = 0; _userMoveCount = 0; _lastAiUpdate = DateTime.Now;
                }

                if (_aimTotalCount > 0 && (DateTime.Now - _lastAimEvent).TotalMilliseconds > AimEventWindowMs)
                {
                    var successRate = _aimSuccessCount / (double)_aimTotalCount;
                    if (successRate < 0.5)
                    {
                        _dynamicFov = Math.Max(GraphicsMath.DegreeToRadian(5f), _dynamicFov - GraphicsMath.DegreeToRadian(0.5f));
                        _dynamicSmoothing = Math.Min(_dynamicSmoothing + 0.5, 10.0);
                    }
                    else if (successRate > 0.8)
                    {
                        _dynamicFov = Math.Min(GraphicsMath.DegreeToRadian(30f), _dynamicFov + GraphicsMath.DegreeToRadian(0.5f));
                        _dynamicSmoothing = Math.Max(_dynamicSmoothing - 0.5, 1.0);
                    }
                    _aimSuccessCount = 0; _aimTotalCount = 0; _lastAimEvent = DateTime.Now;
                }

                var aimResult = _targetSelector.FindBestTarget(GameData, _dynamicFov);
                LastAimFound = aimResult.Found;
                Point aimPixels = Point.Empty;

                if (!_isCalibrated)
                {
                    if (aimResult.Found && GameProcess?.IsWindowActive == true && (DateTime.Now - _lastCalibrateAttempt).TotalMilliseconds > CalibrateRetryMs)
                    {
                        _lastCalibrateAttempt = DateTime.Now;
                        if (Calibrate()) _isCalibrated = true;
                    }
                    IsCalibrated = _isCalibrated;
                    return;
                }

                // === Расчёт фич для AimContext ===
                var nowFrame = DateTime.UtcNow;
                float deltaTimeMs = _lastFrameTime == DateTime.MinValue ? 16f
                    : (float)Math.Clamp((nowFrame - _lastFrameTime).TotalMilliseconds, 1.0, 100.0);
                _lastFrameTime = nowFrame;
                float aimSpeed = (float)userMoveLen;

                float targetAccelMag = 0f;
                if (aimResult.Found)
                {
                    if (aimResult.TargetId == _lastTargetIdForAccel)
                    {
                        var dv = aimResult.TargetVelocity - _lastTargetVelocity;
                        targetAccelMag = dv.Length() / Math.Max(deltaTimeMs, 1f) * 1000f; // в unit/s^2
                    }
                    _lastTargetVelocity = aimResult.TargetVelocity;
                    _lastTargetIdForAccel = aimResult.TargetId;
                }
                else
                {
                    _lastTargetIdForAccel = -1;
                    _lastTargetVelocity = Vector3.Zero;
                }

                var capturedCtx = default(AimContext);
                var desiredDirection = Vector3.Zero;
                var aimDirectionBeforeMove = Vector3.Zero;

                if (aimResult.Found)
                {
                    AimingMath.GetAimAngles(GameData.Player, aimResult.TargetPosition, out _, out var angles);
                    AimingMath.GetAimPixels(angles, _anglePerPixelHorizontal, _anglePerPixelVertical, out aimPixels);

                    capturedCtx = new AimContext(
                        aimResult.Distance,
                        aimResult.TargetPosition,
                        GameData.Player.EyePosition,
                        aimResult.TargetVelocity,
                        deltaTimeMs,
                        aimSpeed,
                        targetAccelMag);
                    var correction = _correctionProvider.GetCorrection(in capturedCtx);

                    aimDirectionBeforeMove = GameData.Player.AimDirection;
                    desiredDirection = (aimResult.TargetPosition - GameData.Player.EyePosition).GetNormalized();

                    aimPixels.X = (int)Math.Round(aimPixels.X - correction.X);
                    aimPixels.Y = (int)Math.Round(aimPixels.Y - correction.Y);
                }

                ApplyHumanizedAimAdjustments(ref aimPixels, aimResult);

                var moveClamped = Math.Abs(aimPixels.X) > 50 || Math.Abs(aimPixels.Y) > 50;
                aimPixels.X = Math.Max(Math.Min(aimPixels.X, 50), -50);
                aimPixels.Y = Math.Max(Math.Min(aimPixels.Y, 50), -50);

                var adapt = _aiAggressiveness;
                if ((DateTime.Now - _inputHandler.LastMouseMoveTime).TotalMilliseconds < UserMouseDeltaResetMs)
                    adapt *= 0.5;

                aimPixels.X = (int)(aimPixels.X * adapt);
                aimPixels.Y = (int)(aimPixels.Y * adapt);

                var shouldWait = false;

                // Сначала доводим прицел, затем стреляем: иначе первый тап уходит
                // в позицию до перемещения мыши.
                var moveApplied = TryMouseMoveNew(aimPixels);
                shouldWait |= moveApplied;

                var shotFired = false;
                if ((isAutoMode || isManualMode) && aimResult.Found && (DateTime.Now - _lastShotTime).TotalMilliseconds > _minShootIntervalMs)
                {
                    lock (_stateLock) { _currentState = AimBotState.DownSuppressed; }
                    shotFired = TryShootTap();
                    shouldWait |= shotFired;
                    _lastShotTime = DateTime.Now;
                }

                if (shotFired) _aimTotalCount++;

                // Обучающий пример ставим только если перемещение реально ушло в игру
                // (не подавлено клампом/адаптацией). Фактическую ошибку после хода
                // измерим на следующем кадре по AimDirection.
                if (moveApplied && !moveClamped && aimResult.Found)
                {
                    _pendingOutcomeCtx = capturedCtx;
                    _pendingDesiredDirection = desiredDirection;
                    _pendingAimDirectionBefore = aimDirectionBeforeMove;
                    _hasPendingOutcome = true;
                }

                if (shouldWait) Thread.Sleep(1); // минимальная пауза

                // === Детект попадания по дельте урона → ConfirmHit() для обучения ===
                if (TryConfirmHitFromDamage()) _aimSuccessCount++;

                if (!aimResult.Found)
                {
                    _activeTargetId = -1;
                    _lastTargetLockTime = DateTime.MinValue;
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[AimBot ERROR] {ex.Message}\n{ex.StackTrace}");
            }
        }

        /// <summary>
        /// Замеряет фактическую угловую ошибку после применённого хода мыши
        /// (на следующем кадре, когда игра обновила AimDirection) и отдаёт её
        /// провайдеру как остаток. Если направление не изменилось — ход ещё не
        /// применён/подавлен, такой кадр в обучение не идёт.
        /// </summary>
        private void ResolvePendingOutcome()
        {
            if (!_hasPendingOutcome) return;
            _hasPendingOutcome = false;
            if (GameData?.Player == null || !GameData.Player.IsAlive()) return;

            var aimDirectionAfter = GameData.Player.AimDirection;
            if (Vector3.Dot(aimDirectionAfter, _pendingAimDirectionBefore) > 0.999999f) return;

            var horizontalError = _pendingDesiredDirection.GetSignedAngleTo(aimDirectionAfter, new Vector3(0, 0, 1));
            var verticalError = _pendingDesiredDirection.GetSignedAngleTo(aimDirectionAfter,
                Vector3.Cross(_pendingDesiredDirection, new Vector3(0, 0, 1)).GetNormalized());

            var fovRatio = 90.0 / Player.Fov;
            var residualX = (float)Math.Clamp(horizontalError / _anglePerPixelHorizontal * fovRatio, -50, 50);
            var residualY = (float)Math.Clamp(verticalError / _anglePerPixelVertical * fovRatio, -50, 50);

            var obsCtx = _pendingOutcomeCtx;
            _correctionProvider.AddObservation(in obsCtx, residualX, residualY);
        }

        private bool TryShootTap()
        {
            var shouldFire = false;
            lock (_stateLock)
            {
                if (_currentState == AimBotState.DownSuppressed)
                {
                    shouldFire = true;
                    _currentState = AimBotState.Up;
                }
            }
            if (!shouldFire) return false;

            Utility.MouseLeftDown();
            try
            {
                Thread.Sleep(15); // короткое удержание, чтобы игра засчитала выстрел
            }
            finally
            {
                Utility.MouseLeftUp();
            }
            return true;
        }

        private void ApplyHumanizedAimAdjustments(ref Point aimPixels, AimTargetResult aimResult)
        {
            if (!aimResult.Found)
            {
                _activeTargetId = -1;
                _lastTargetLockTime = DateTime.MinValue;
                return;
            }

            if (aimResult.TargetId != _activeTargetId)
            {
                _activeTargetId = aimResult.TargetId;
                _lastTargetLockTime = DateTime.Now;
            }

            var lockDuration = (DateTime.Now - _lastTargetLockTime).TotalMilliseconds;
            var pixelDistance = Math.Sqrt(aimPixels.X * (double)aimPixels.X + aimPixels.Y * (double)aimPixels.Y);

            if (pixelDistance > 0)
            {
                var gain = Math.Clamp(pixelDistance / _humanEaseDistancePixels, _humanMinimumGain, 1.0);
                aimPixels.X = (int)Math.Round(aimPixels.X * gain);
                aimPixels.Y = (int)Math.Round(aimPixels.Y * gain);
            }

            if (lockDuration > _lockJitterStartMs && pixelDistance < 8)
            {
                var jitterRange = lockDuration > _lockJitterStrongMs ? 2 : 1;
                aimPixels.X += _humanizationRandom.Next(-jitterRange, jitterRange + 1);
                aimPixels.Y += _humanizationRandom.Next(-jitterRange, jitterRange + 1);
            }
        }

        private bool TryConfirmHitFromDamage()
        {
            try
            {
                if (GameProcess?.Process == null || GameProcess.ModuleClient == null) return false;
                var localController = GameProcess.ModuleClient.Read<IntPtr>(Offsets.dwLocalPlayerController);
                if (localController == IntPtr.Zero) return false;
                var actionTracking = GameProcess.Read<IntPtr>(
                    IntPtr.Add(localController, Offsets.m_pActionTrackingServices));
                if (actionTracking == IntPtr.Zero) return false;
                float currentDamage = GameProcess.Read<float>(
                    IntPtr.Add(actionTracking, Offsets.m_flTotalRoundDamageDealt));

                // Сначала калибруем (например, после перезахода в раунд damage может сброситься).
                if (currentDamage < _aimBotLastDamage)
                {
                    _aimBotLastDamage = currentDamage;
                    return false;
                }

                if (currentDamage > _aimBotLastDamage)
                {
                    _correctionProvider.ConfirmHit();
                    _aimBotLastDamage = currentDamage;
                    return true;
                }
            }
            catch
            {
                // Чтение памяти может вернуть мусор — глушим, цикл аим-бота не должен падать.
            }
            return false;
        }

        private bool Calibrate()
        {
            var horizontalSamples = new List<double>();
            foreach (var d in new[] { 100, -200, 300 })
            {
                var sample = CalibrationMeasureHorizontalAnglePerPixel(d);
                if (sample > 0) horizontalSamples.Add(sample);
            }
            if (horizontalSamples.Count == 0) return false;

            var verticalSamples = new List<double>();
            foreach (var d in new[] { 60, -120, 180 })
            {
                var sample = CalibrationMeasureVerticalAnglePerPixel(d);
                if (sample > 0) verticalSamples.Add(sample);
            }

            _anglePerPixelHorizontal = horizontalSamples.Average();
            _anglePerPixelVertical = verticalSamples.Count > 0 ? verticalSamples.Average() : _anglePerPixelHorizontal;
            return true;
        }

        private double CalibrationMeasureHorizontalAnglePerPixel(int deltaPixels)
        {
            Thread.Sleep(100);
            if (GameData?.Player == null) return 0.0;
            var yawStart = AimingMath.GetYaw(GameData.Player.EyeDirection);
            Utility.MouseMove(deltaPixels, 0);
            Thread.Sleep(100);
            var yawEnd = GameData?.Player != null ? AimingMath.GetYaw(GameData.Player.EyeDirection) : yawStart;
            Utility.MouseMove(-deltaPixels, 0); // возвращаем прицел обратно (net-zero)
            Thread.Sleep(50);
            if (GameData?.Player == null) return 0.0;
            return Math.Abs(AimingMath.NormalizeRadians(yawEnd - yawStart)) / Math.Abs(deltaPixels);
        }

        private double CalibrationMeasureVerticalAnglePerPixel(int deltaPixels)
        {
            Thread.Sleep(100);
            if (GameData?.Player == null) return 0.0;
            var pitchStart = AimingMath.GetPitch(GameData.Player.EyeDirection);
            Utility.MouseMove(0, deltaPixels);
            Thread.Sleep(100);
            var pitchEnd = GameData?.Player != null ? AimingMath.GetPitch(GameData.Player.EyeDirection) : pitchStart;
            Utility.MouseMove(0, -deltaPixels); // возвращаем прицел обратно (net-zero)
            Thread.Sleep(50);
            if (GameData?.Player == null) return 0.0;
            return Math.Abs(pitchEnd - pitchStart) / Math.Abs(deltaPixels);
        }
    }
}