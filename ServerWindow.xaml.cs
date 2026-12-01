using System;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Security.Cryptography;
using System.Text;
using System.Net.Http;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Open.Nat;

namespace KVANTLauncher
{
    public partial class ServerWindow : Window
    {
        private string _nickname;
        private string _virtualIp;
        private string _realIp = "";
        private HubConnection? _connection;
        private IHost? _host; // ASP.NET Core host
        private static readonly HttpClient _httpClient = new HttpClient();
        private NatDevice? _device;
        private Mapping? _currentMapping;
        private int _hubPort = 5000;

        /// <summary>Ключ доступа к сети: его вводит гость, у хоста — свой. Проверяется на входе в хаб.</summary>
        private string _roomKey = "";

        public ServerWindow(string nickname)
        {
            InitializeComponent();
            _nickname = string.IsNullOrWhiteSpace(nickname) ? "User_" + Environment.MachineName : nickname;

            if (TxtUserNick != null) TxtUserNick.Text = _nickname;

            _virtualIp = GenerateStaticIP(_nickname); // Default IP
            if (TxtVirtualIP != null) TxtVirtualIP.Text = _virtualIp;

            // Внешний IP НЕ запрашиваем сразу: он запрашивается только когда пользователь
            // явно включает сеть (кнопка питания) — приватность (см. план, A5).
        }

        private async void FetchPublicIP()
        {
            try
            {
                _realIp = await _httpClient.GetStringAsync("https://api.ipify.org");
                Dispatcher.Invoke(() => {
                    if (TxtPublicIP != null) TxtPublicIP.Text = Services.Localization.Format("Server_RealIp", _realIp);
                    if (BtnCopyRealIP != null) BtnCopyRealIP.Visibility = Visibility.Visible;
                });
            }
            catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось получить внешний IP", ex); }
        }

        private string GenerateStaticIP(string input, string networkContext = "LOCAL")
        {
            using (MD5 md5 = MD5.Create())
            {
                // Если сеть не выбрана, используем дефолтный 26.174.x.y (как Radmin)
                byte[] netHash = md5.ComputeHash(Encoding.UTF8.GetBytes(networkContext));
                byte netByte = (byte)(netHash[0] % 250 + 1);

                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
                return $"26.{netByte}.{hash[0]}.{hash[1]}";
            }
        }

        /// <summary>Случайный 8-символьный ключ сети (без похожих символов).</summary>
        private static string GenerateRoomKey()
        {
            const string chars = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
            var sb = new StringBuilder(8);
            for (int i = 0; i < 8; i++)
                sb.Append(chars[RandomNumberGenerator.GetInt32(chars.Length)]);
            return sb.ToString();
        }

        /// <summary>
        /// Подключение к хабу. Возвращает false при любой ошибке (включая неверный ключ —
        /// сервер отвечает 401 и разрывает соединение).
        /// </summary>
        private async Task<bool> ConnectToHubAsync(string url, string accessKey)
        {
            try
            {
                if (_connection != null) await _connection.DisposeAsync();

                _connection = new HubConnectionBuilder()
                    .WithUrl(url, o => o.AccessTokenProvider = () => Task.FromResult<string?>(accessKey))
                    .WithAutomaticReconnect()
                    .Build();

                _connection.On<string, string, string>("PlayerConnected", (room, nick, vip) => {
                    Dispatcher.Invoke(() => AddPlayerToList(nick, true, vip));
                });

                await _connection.StartAsync();

                // Сервер может оборвать соединение уже после handshake (неверный ключ) —
                // проверяем фактическое состояние, а не только исход StartAsync.
                if (_connection.State != HubConnectionState.Connected)
                {
                    await _connection.DisposeAsync();
                    _connection = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось подключиться к хабу", ex);
                try { if (_connection != null) await _connection.DisposeAsync(); } catch { /* уже закрыто */ }
                _connection = null;
                return false;
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

        /// <summary>
        /// Освобождение сетевых ресурсов: UPnP-маппинги (25565/tcp+udp, 5000/tcp), SignalR-хаб,
        /// клиентское подключение. Вызывается и из «Отключиться», и при закрытии окна крестиком —
        /// раньше закрытие окна оставляло порты открытыми в роутере до перезагрузки.
        /// </summary>
        private async Task CleanupNetworkAsync()
        {
            try
            {
                if (_device != null)
                {
                    if (_currentMapping != null)
                    {
                        try { await _device.DeletePortMapAsync(_currentMapping); }
                        catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось снять проброс 25565/tcp", ex); }
                    }
                    // UDP-проброс 25565 создавался при включении, но раньше не удалялся никогда
                    try { await _device.DeletePortMapAsync(new Mapping(Protocol.Udp, 25565, 25565, "KVANT MC Server")); }
                    catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось снять проброс 25565/udp", ex); }
                    try { await _device.DeletePortMapAsync(new Mapping(Protocol.Tcp, _hubPort, _hubPort, "KVANT Lobby Hub")); }
                    catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось снять проброс хаба", ex); }
                    _device = null;
                    _currentMapping = null;
                }

                if (_host != null) { await _host.StopAsync(); _host = null; }
                if (_connection != null) { await _connection.DisposeAsync(); _connection = null; }
            }
            catch (Exception ex)
            {
                KVANTLauncher.Services.LauncherLog.Error("ServerWindow: ошибка очистки сетевых ресурсов", ex);
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            try
            {
                // Сетевые ресурсы надо освободить ДО закрытия окна: UPnP-маппинги живут в роутере,
                // а хаб — до выхода из приложения. Ждём максимум 3 секунды, чтобы не подвесить UI.
                Task.Run(CleanupNetworkAsync).Wait(TimeSpan.FromSeconds(3));
            }
            catch (Exception ex)
            {
                KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось очистить ресурсы при закрытии", ex);
            }
            base.OnClosing(e);
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left) DragMove();
        }

        private void BtnPower_Checked(object sender, RoutedEventArgs e)
        {
            if (EntranceContainer == null) return;
            EntranceContainer.Opacity = 1;
            EntranceContainer.IsEnabled = true;
            if (TxtPublicIP != null) TxtPublicIP.Text = Services.Localization.Get("Server_RealIpLoading");
            // Явное действие пользователя = согласие на запрос внешнего IP
            FetchPublicIP();
        }

        private async void BtnPower_Unchecked(object sender, RoutedEventArgs e)
        {
            if (EntranceContainer == null) return;
            EntranceContainer.Opacity = 0.3;
            EntranceContainer.IsEnabled = false;

            // Если мы были в комнате, выходим
            if (ServerActivePanel != null && ServerActivePanel.Visibility == Visibility.Visible)
            {
                await CleanupNetworkAsync();
                HostAddressBanner.Visibility = Visibility.Collapsed;
                BtnShowServerMain_Click(null!, null!);
            }

            if (_connection != null)
            {
                try { await _connection.StopAsync(); }
                catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: ошибка остановки подключения к хабу", ex); }
            }

            _realIp = "";
            if (TxtPublicIP != null) TxtPublicIP.Text = Services.Localization.Get("Server_RealIpEmpty");
            if (BtnCopyRealIP != null) BtnCopyRealIP.Visibility = Visibility.Collapsed;
        }

        private void CheckOverlay_Checked(object sender, RoutedEventArgs e) => Topmost = true;
        private void CheckOverlay_Unchecked(object sender, RoutedEventArgs e) => Topmost = false;

        private void BtnShowCreatePanel_Click(object sender, RoutedEventArgs e)
        {
            ServerCreatePanel.Visibility = Visibility.Visible;
            ServerJoinPanel.Visibility = Visibility.Collapsed;
        }

        private void BtnShowJoinPanel_Click(object sender, RoutedEventArgs e)
        {
            ServerCreatePanel.Visibility = Visibility.Collapsed;
            ServerJoinPanel.Visibility = Visibility.Visible;
        }

        private void BtnShowServerMain_Click(object sender, RoutedEventArgs e)
        {
            EntranceContainer.Visibility = Visibility.Visible;
            ServerActivePanel.Visibility = Visibility.Collapsed;
            ServerCreatePanel.Visibility = Visibility.Collapsed;
            ServerJoinPanel.Visibility = Visibility.Collapsed;
        }

        private async void BtnConfirmCreate_Click(object sender, RoutedEventArgs e)
        {
            string name = TxtNewRoomName.Text;
            if (string.IsNullOrWhiteSpace(name)) name = "MyNetwork";

            // Ключ доступа: либо введён пользователем (от 4 символов), либо генерируем сами
            // и показываем — без ключа войти в сеть сможет любой.
            string key = (TxtNewRoomPass.Password ?? "").Trim();
            if (key.Length > 0 && key.Length < 4)
            {
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_KeyTooShort"), "KVANT",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (key.Length == 0) key = GenerateRoomKey();
            _roomKey = key;            BtnConfirmCreate.Content = Services.Localization.Get("Server_StartingServer");
            BtnConfirmCreate.IsEnabled = false;

            // 1. Запускаем встроенный SignalR сервер (Hub) — с проверкой ключа на входе
            bool hubOk = await StartInternalHubAsync(_roomKey);
            if (!hubOk)
            {
                ResetCreateButton();
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_HubStartFailed"),
                    Services.Localization.Get("Server_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            // 2. Открываем порты через UPnP (Minecraft и наш Hub)
            bool upnpOk = await SetupUPnPAsync();
            if (!upnpOk)
            {
                // Проброс не удался — работаем по локальной сети, предупреждаем честно
                System.Windows.MessageBox.Show(
                    Services.Localization.Get("Server_UpnpFailed"),
                    Services.Localization.Get("Server_UpnpErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            // 3. Подключаемся к своему же хабу (localhost — ключ уже известен, отказа не будет)
            bool connected = await ConnectToHubAsync($"http://localhost:{_hubPort}/chat", _roomKey);
            if (!connected)
            {
                ResetCreateButton();
                await CleanupNetworkAsync();
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_ConnectOwnFailed"),
                    Services.Localization.Get("Server_ErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            EnterActiveMode(name);
            ResetCreateButton();
        }

        private void ResetCreateButton()
        {
            BtnConfirmCreate.Content = Services.Localization.Get("Server_OpenInternet");
            BtnConfirmCreate.IsEnabled = true;
        }

        private async Task<bool> StartInternalHubAsync(string roomKey)
        {
            try
            {
                if (_host != null) await _host.StopAsync();

                var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();
                builder.Logging.ClearProviders();
                builder.Services.AddSignalR();

                var app = builder.Build();

                // Проверка ключа доступа ДО обработчика SignalR: неверный/отсутствующий ключ = 401.
                // Раньше хаб был открыт для всех, кто достучался до 0.0.0.0:5000 через UPnP.
                string expectedKey = roomKey;
                app.Use(async (context, next) =>
                {
                    if (context.Request.Path == "/chat" &&
                        !string.Equals(context.Request.Query["access_token"].ToString(), expectedKey, StringComparison.Ordinal))
                    {
                        context.Response.StatusCode = 401;
                        return;
                    }
                    await next();
                });

                app.MapHub<KvantHub>("/chat");

                _ = app.RunAsync($"http://0.0.0.0:{_hubPort}");
                _host = app;
                return true;
            }
            catch (Exception ex)
            {
                KVANTLauncher.Services.LauncherLog.Error("ServerWindow: не удалось запустить хаб", ex);
                _host = null;
                return false;
            }
        }

        private async Task<bool> SetupUPnPAsync()
        {
            try
            {
                var discoverer = new NatDiscoverer();
                var cts = new System.Threading.CancellationTokenSource(3000);
                _device = await discoverer.DiscoverDeviceAsync(PortMapper.Upnp, cts);

                if (_device == null) return false;

                // Пробрасываем порт 25565 (Minecraft по умолчанию) и 5000 (наш Hub)
                _currentMapping = new Mapping(Protocol.Tcp, 25565, 25565, "KVANT MC Server");
                await _device.CreatePortMapAsync(_currentMapping);
                await _device.CreatePortMapAsync(new Mapping(Protocol.Udp, 25565, 25565, "KVANT MC Server"));

                // Пробрасываем порт для SignalR
                await _device.CreatePortMapAsync(new Mapping(Protocol.Tcp, _hubPort, _hubPort, "KVANT Lobby Hub"));

                var ip = await _device.GetExternalIPAsync();
                Dispatcher.Invoke(() => {
                    if (TxtHostPublicAddress != null) TxtHostPublicAddress.Text = $"{ip}:25565";
                    if (HostAddressBanner != null) HostAddressBanner.Visibility = Visibility.Visible;
                });

                return true;
            }
            catch (Exception ex)
            {
                KVANTLauncher.Services.LauncherLog.Error("ServerWindow: UPnP-проброс не удался", ex);
                return false;
            }
        }

        private async void BtnConfirmJoin_Click(object sender, RoutedEventArgs e)
        {
            string hostIP = TxtRoomId.Text; // Теперь в поле ID вводим IP хоста
            if (string.IsNullOrWhiteSpace(hostIP))
            {
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_EnterHostIp"));
                return;
            }

            string key = (TxtRoomPass.Password ?? "").Trim();
            if (key.Length == 0)
            {
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_EnterKey"), "KVANT",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            _roomKey = key;

            BtnConfirmJoin.Content = Services.Localization.Get("Server_Connecting");
            BtnConfirmJoin.IsEnabled = false;

            // В активный режим переходим ТОЛЬКО при успешном подключении —
            // раньше окно «успешно» входило в сеть и без связи с хостом.
            bool connected = await ConnectToHubAsync($"http://{hostIP}:{_hubPort}/chat", _roomKey);

            BtnConfirmJoin.Content = Services.Localization.Get("Server_EstablishLink");
            BtnConfirmJoin.IsEnabled = true;

            if (!connected)
            {
                System.Windows.MessageBox.Show(
                    Services.Localization.Format("Server_ConnectFailed", _hubPort),
                    Services.Localization.Get("Server_ConnectErrorTitle"), MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            EnterActiveMode(hostIP);
        }

        private async void EnterActiveMode(string title)
        {
            EntranceContainer.Visibility = Visibility.Collapsed;
            ServerActivePanel.Visibility = Visibility.Visible;

            // Обновляем IP под текущую сеть
            _virtualIp = GenerateStaticIP(_nickname, title);
            if (TxtVirtualIP != null) TxtVirtualIP.Text = _virtualIp;

            PlayerListContainer.Children.Clear();
            AddPlayerToList(Services.Localization.Format("Server_You", _nickname), true, _virtualIp);

            // Ключ сети: у хоста — сгенерированный/введённый, у гостя — введённый при входе.
            // Показываем его, чтобы можно было передать друзьям.
            if (TxtRoomKey != null && RoomKeyBanner != null)
            {
                if (string.IsNullOrEmpty(_roomKey))
                {
                    RoomKeyBanner.Visibility = Visibility.Collapsed;
                }
                else
                {
                    TxtRoomKey.Text = Services.Localization.Format("Server_RoomKeyLine", _roomKey);
                    RoomKeyBanner.Visibility = Visibility.Visible;
                }
            }

            // Сообщаем всем в этой "сети" через SignalR
            if (_connection?.State == HubConnectionState.Connected)
            {
                try {
                    await _connection.InvokeAsync("JoinNetwork", title, _nickname, _virtualIp);
                } catch (Exception ex) { KVANTLauncher.Services.LauncherLog.Error("ServerWindow: JoinNetwork не выполнен", ex); }
            }
            // Раньше здесь добавлялся выдуманный игрок «Friend_Developer» для вида — обман пользователя.
        }

        private async void BtnLeaveRoom_Click(object sender, RoutedEventArgs e)
        {
            await CleanupNetworkAsync();

            if (TxtRoomKey != null) TxtRoomKey.Text = "";
            if (RoomKeyBanner != null) RoomKeyBanner.Visibility = Visibility.Collapsed;
            HostAddressBanner.Visibility = Visibility.Collapsed;
            BtnShowServerMain_Click(null!, null!);
        }

        private void AddPlayerToList(string nick, bool isOnline, string vIp = "")
        {
            var border = new Border
            {
                Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(24, 24, 27)),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                Margin = new Thickness(0, 0, 0, 6),
                BorderBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(39, 39, 42)),
                BorderThickness = new Thickness(1)
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var sp = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            sp.Children.Add(new System.Windows.Shapes.Ellipse {
                Width = 10, Height = 10,
                Fill = isOnline ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 185, 129)) : System.Windows.Media.Brushes.Gray,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(5, 0, 12, 0)
            });
            sp.Children.Add(new TextBlock {
                Text = nick,
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 13,
                FontWeight = FontWeights.SemiBold
            });

            grid.Children.Add(sp);

            if (!string.IsNullOrEmpty(vIp))
            {
                var tip = new TextBlock {
                    Text = vIp,
                    Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(82, 82, 91)),
                    FontSize = 11,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                    Margin = new Thickness(0,0,5,0)
                };
                Grid.SetColumn(tip, 1);
                grid.Children.Add(tip);
            }

            border.Child = grid;
            PlayerListContainer.Children.Add(border);
        }

        private void BtnCopyRealIP_Click(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(_realIp))
            {
                System.Windows.Clipboard.SetText(_realIp);
                System.Windows.MessageBox.Show(Services.Localization.Get("Server_RealIpCopied"), "KVANT", MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void BtnCopyIP_Click(object sender, RoutedEventArgs e)
        {
            System.Windows.Clipboard.SetText(_virtualIp);
        }

        private void BtnCopyRoomKey_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_roomKey)) return;
            System.Windows.Clipboard.SetText(_roomKey);

            if (sender is System.Windows.Controls.Button btn)
            {
                string old = btn.Content?.ToString() ?? Services.Localization.Get("Server_Copy");
                btn.Content = "✓";
                _ = Task.Run(async () =>
                {
                    await Task.Delay(1200);
                    Dispatcher.Invoke(() => btn.Content = old);
                });
            }
        }
    }

    // Встроенный SignalR хаб, который будет работать прямо в лаунчере.
    // Доступ защищён middleware в StartInternalHubAsync (401 при неверном ключе).
    public class KvantHub : Hub
    {
        public async Task JoinNetwork(string room, string nick, string vip)
        {
            // Мы просто пересылаем всем остальным игрокам в этой "комнате" (на этом сервере) данные о новом игроке
            await Clients.Others.SendAsync("PlayerConnected", room, nick, vip);
        }
    }
}
