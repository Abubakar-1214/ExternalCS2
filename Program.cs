using System;
using System.Threading;
using CS2GameHelper.Core;
using CS2GameHelper.Data.Game;
using CS2GameHelper.Features;
using CS2GameHelper.Graphics;
using CS2GameHelper.Utils;
using Keys = CS2GameHelper.Utils.Keys;

namespace CS2GameHelper;

public sealed class Program : IDisposable
{
    private readonly GameProcess _gameProcess;
    private readonly GameData _gameData;
    private readonly UserInputHandler _inputHandler; // ← ЕДИНЫЙ ИСТОЧНИК ВВОДА
    private readonly ModernGraphics _graphics;
    private TriggerBot? _triggerBot;
    private AimBot? _aimBot;
    private BombTimer? _bombTimer;
    private VoteTeller? _voteTeller;
    private Keys _appliedTriggerBotKey;
    private readonly ConfigManager _config;
    private bool _disposed;

    private Program(ConfigManager config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        Offsets.UpdateOffsets().GetAwaiter().GetResult();

        _gameProcess = new GameProcess();
        _gameProcess.Start();

        _gameData = new GameData(_gameProcess);
        _gameData.Start();

        // Создаём ЕДИНСТВЕННЫЙ UserInputHandler
        _inputHandler = new UserInputHandler();

        // Передаём его в компоненты, которые нуждаются во вводе
        _graphics = new ModernGraphics(_gameProcess, _gameData, _inputHandler, _config);
        _graphics.Start();

        SyncServices();
    }

    /// <summary>
    /// Reconciles the running service threads with the live config so menu toggles
    /// take effect immediately (start/stop) without restarting the app.
    /// </summary>
    public void SyncServices()
    {
        if (_disposed) return;

        if (_triggerBot != null && _appliedTriggerBotKey != _config.TriggerBotKey)
        {
            _triggerBot.Dispose();
            _triggerBot = null;
        }
        if (_config.TriggerBot)
        {
            if (_triggerBot == null)
            {
                _triggerBot = new TriggerBot(_gameProcess, _gameData, _inputHandler);
                _appliedTriggerBotKey = _config.TriggerBotKey;
                _triggerBot.Start();
            }
        }
        else if (_triggerBot != null)
        {
            _triggerBot.Dispose();
            _triggerBot = null;
        }

        if (_config.AimBot)
        {
            if (_aimBot == null)
            {
                _aimBot = new AimBot(_gameProcess, _gameData, _inputHandler); // ← передаём inputHandler
                _aimBot.Start();
            }
        }
        else if (_aimBot != null)
        {
            _aimBot.Dispose();
            _aimBot = null;
            AimBot.LastAimFound = false;
            AimBot.IsCalibrated = false;
        }

        if (_config.BombTimer)
        {
            if (_bombTimer == null)
            {
                _bombTimer = new BombTimer(_graphics);
                _bombTimer.Start();
            }
        }
        else if (_bombTimer != null)
        {
            _bombTimer.Dispose();
            _bombTimer = null;
        }

        if (_config.VoteTeller.Enabled)
        {
            if (_voteTeller == null)
            {
                _voteTeller = new VoteTeller(_gameProcess);
                _voteTeller.Start();
            }
        }
        else if (_voteTeller != null)
        {
            _voteTeller.Dispose();
            _voteTeller = null;
        }
    }

    public static void Main()
    {
        User32.TryEnablePerMonitorDpiAwareness();

        var config = ConfigManager.Load();
        using var program = new Program(config);

        Console.WriteLine("CS2GameHelper started!");
        Console.WriteLine("Controls:");
        if (config.MenuToggleKey == Keys.None)
        {
            Console.WriteLine("  Menu hotkey is disabled");
        }
        else
        {
            Console.WriteLine($"  {OverlayMenu.FormatKey(config.MenuToggleKey)} - Toggle settings menu");
        }
        Console.WriteLine("  F11 - Toggle overlay visibility");
        Console.WriteLine("  Alt+Z - Temporarily hide overlay");
        Console.WriteLine("  Close this window to exit");
        Console.WriteLine();

        // Create a simple message loop instead of blocking on console input.
        // CancellationTokenSource — atomic, безопасно дергать из консольного потока,
        // основной цикл просыпается по WaitOne сразу.
        using var runCts = new CancellationTokenSource();
        Thread consoleThread = new Thread(() =>
        {
            try
            {
                while (!runCts.IsCancellationRequested)
                {
                    if (Console.KeyAvailable)
                    {
                        var key = Console.ReadKey(true).Key;
                        if (key == ConsoleKey.Q || key == ConsoleKey.Escape)
                        {
                            runCts.Cancel();
                            break;
                        }
                    }
                    if (runCts.Token.WaitHandle.WaitOne(100)) break;
                }
            }
            catch
            {
                // Console might not be available in some scenarios
            }
        });

        consoleThread.IsBackground = true;
        consoleThread.Start();

        // Main application loop — периодически применяем изменения конфига из меню
        while (!runCts.Token.WaitHandle.WaitOne(100))
        {
            program.SyncServices();
        }

        // Аккуратно дожидаемся завершения консольного потока.
        consoleThread.Join(TimeSpan.FromSeconds(1));

        Console.WriteLine("Shutting down...");
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    private void Dispose(bool disposing)
    {
        if (_disposed) return;

        if (disposing)
        {
            // ВАЖНО: Dispose в обратном порядке создания
            _voteTeller?.Dispose();
            _bombTimer?.Dispose();
            _aimBot?.Dispose();
            _triggerBot?.Dispose();
            _graphics?.Dispose();
            _inputHandler?.Dispose(); // ← освобождаем хуки
            _gameData?.Dispose();
            _gameProcess?.Dispose();
        }

        _disposed = true;
    }
}