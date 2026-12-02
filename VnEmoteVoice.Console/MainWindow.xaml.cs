using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using VnEmoteVoice.Core;

namespace VnEmoteVoice.Console
{
    public partial class MainWindow : Window
    {
        private static readonly Brush NormalForeground;
        private static readonly Brush ActiveForeground = Brushes.White;
        private static readonly Brush ActiveBackground;

        static MainWindow()
        {
            var norm = new SolidColorBrush(Color.FromArgb(220, 240, 246, 252));
            norm.Freeze();
            NormalForeground = norm;

            var act = new SolidColorBrush(Color.FromRgb(124, 58, 237));
            act.Freeze();
            ActiveBackground = act;
        }

        private readonly VoiceManager _voiceManager;
        private List<TextSegment> _segments = new();
        private int _currentSegmentIndex = 0;
        private bool _isPlaying = false;
        private bool _isPaused = false;
        private bool _autoScrollEnabled = true;
        private string _fullPlainText = string.Empty;
        /// <summary>Flag para ignorar TextChanged cuando el cambio es programático (resaltado de segmento).</summary>
        private bool _isHighlighting = false;
        /// <summary>Flag que indica si el usuario hizo clic en un segmento para forzar un salto inmediato.</summary>
        private bool _jumpRequested = false;
        /// <summary>Temporizador para amortiguar (debounce) eventos de sliders durante la reproducción.</summary>
        private System.Windows.Threading.DispatcherTimer? _sliderDebounceTimer;
        /// <summary>Control de cancelación y tarea activa para serializar la reproducción y evitar bucles concurrentes.</summary>
        private CancellationTokenSource? _playbackCts;
        private Task? _playbackTask;
        private int _tempFileCounter = 0;
        private static readonly string TempAudioDir = Path.Combine(Path.GetTempPath(), "VnEmoteVoice");

        /// <summary>Ruta al archivo .onnx del modelo Piper externo seleccionado por el usuario.</summary>
        private string _piperOnnxPath = string.Empty;
        /// <summary>Ruta al archivo .json de configuración del modelo Piper externo.</summary>
        private string _piperJsonPath = string.Empty;

        /// <summary>Ventana no modal de búsqueda y reemplazo de texto estilo Notepad.</summary>
        private FindReplaceWindow? _findReplaceWindow;
        private string _lastSearchQuery = string.Empty;
        private bool _lastMatchCase = false;
        private bool _lastWholeWord = false;

        public MainWindow()
        {
            _voiceManager = new VoiceManager();
            InitializeComponent();
            LocalizationManager.InitializeFromSystem();
            ApplyLanguageToUI();
            LoadLanguagesAndDefaultVoice();
            SetInitialText(LocalizationManager.GetString("Editor_WelcomeText"));
            UpdateEditorFooterButtonsState();
        }

        private void SetInitialText(string text)
        {
            RtbInput.Document.Blocks.Clear();
            Paragraph p = new Paragraph();
            AppendTextWithLineBreaks(p, text, null, Brushes.White, null);
            RtbInput.Document.Blocks.Add(p);
            _fullPlainText = text;
            UpdateCharCount();
        }

        /// <summary>
        /// Agrega texto a un párrafo respetando fielmente todos los saltos de línea (\r\n o \n) mediante elementos LineBreak.
        /// Permite especificar fondo, color y grosor de fuente para resaltar segmentos activos.
        /// </summary>
        private static void AppendTextWithLineBreaks(Paragraph p, string text, Brush? background, Brush foreground, object? tag, FontWeight? fontWeight = null)
        {
            if (string.IsNullOrEmpty(text)) return;

            string[] lines = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            for (int j = 0; j < lines.Length; j++)
            {
                if (lines[j].Length > 0)
                {
                    Run run = new Run(lines[j])
                    {
                        Foreground = foreground,
                        FontWeight = fontWeight ?? FontWeights.Normal
                    };
                    if (background != null) run.Background = background;
                    if (tag != null) run.Tag = tag;
                    p.Inlines.Add(run);
                }

                if (j < lines.Length - 1)
                {
                    p.Inlines.Add(new LineBreak());
                }
            }
        }

        private string GetPlainTextFromRichTextBox()
        {
            TextRange textRange = new TextRange(RtbInput.Document.ContentStart, RtbInput.Document.ContentEnd);
            return textRange.Text.TrimEnd('\r', '\n');
        }

        /// <summary>
        /// Carga los idiomas disponibles en el ComboBox y selecciona automáticamente el idioma
        /// y la voz predeterminados según la configuración del sistema operativo.
        /// </summary>
        private void LoadLanguagesAndDefaultVoice()
        {
            try
            {
                var languages = _voiceManager.GetAvailableLanguages();
                CbLanguage.ItemsSource = languages;

                var (sysLang, sysVoiceName) = _voiceManager.GetSystemDefaultLanguageAndVoice();

                // 1. Buscar coincidencia exacta con el idioma del sistema (ej: "es-MX", "es-ES", "en-US")
                string? matchedLang = languages.FirstOrDefault(l => string.Equals(l, sysLang, StringComparison.OrdinalIgnoreCase));

                // 2. Si no hay coincidencia exacta, buscar por el código de idioma principal (ej: "es" o "en")
                if (string.IsNullOrEmpty(matchedLang) && !string.IsNullOrEmpty(sysLang))
                {
                    string primaryLang = sysLang.Split('-')[0];
                    matchedLang = languages.FirstOrDefault(l => l.StartsWith(primaryLang, StringComparison.OrdinalIgnoreCase));
                }

                // 3. Fallback: idioma español si existe, o el primer idioma de la lista
                if (string.IsNullOrEmpty(matchedLang))
                {
                    matchedLang = languages.FirstOrDefault(l => l.StartsWith("es", StringComparison.OrdinalIgnoreCase))
                                  ?? (languages.Count > 0 ? languages[0] : null);
                }

                if (!string.IsNullOrEmpty(matchedLang))
                {
                    CbLanguage.SelectedItem = matchedLang;
                    SelectDefaultSystemVoice(sysVoiceName);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error al cargar idiomas: {ex.Message}");
            }
        }

        /// <summary>
        /// Selecciona en el ComboBox de voces la voz correspondiente a la predeterminada del sistema operativo.
        /// Si no se encuentra en el idioma seleccionado, selecciona la primera voz disponible.
        /// </summary>
        private void SelectDefaultSystemVoice(string sysVoiceName = "")
        {
            if (CbVoices.Items.Count == 0) return;

            if (string.IsNullOrEmpty(sysVoiceName))
            {
                var (_, defaultVoice) = _voiceManager.GetSystemDefaultLanguageAndVoice();
                sysVoiceName = defaultVoice;
            }

            if (!string.IsNullOrEmpty(sysVoiceName))
            {
                string baseSysVoice = VoiceManager.ExtractVoiceName(sysVoiceName);

                foreach (var item in CbVoices.Items)
                {
                    string voiceStr = item?.ToString() ?? "";
                    string baseItemVoice = VoiceManager.ExtractVoiceName(voiceStr);

                    if (string.Equals(baseItemVoice, baseSysVoice, StringComparison.OrdinalIgnoreCase) ||
                        voiceStr.StartsWith(baseSysVoice, StringComparison.OrdinalIgnoreCase))
                    {
                        CbVoices.SelectedItem = item;
                        return;
                    }
                }
            }

            if (CbVoices.SelectedIndex < 0 && CbVoices.Items.Count > 0)
            {
                CbVoices.SelectedIndex = 0;
            }
        }

        private void ChkExternalModel_Checked(object sender, RoutedEventArgs e)
        {
            if (LblLanguageTitle != null)
                LblLanguageTitle.Text = LocalizationManager.GetString("Panel_ModelSelectorTitle");

            // Ocultar selector de voz
            if (PanelVoiceSelector != null)
                PanelVoiceSelector.Visibility = Visibility.Collapsed;

            // Convertir selector de idiomas a selector de modelos con opciones externas
            CbLanguage.ItemsSource = new List<string>
            {
                PiperVoiceEngine.ExternalVoiceDisplayName,
                VoiceStudioApiEngine.ExternalVoiceDisplayName
            };
            CbLanguage.SelectedIndex = 0;

            // Actualizar visibilidad de paneles externos según selección inicial
            UpdateExternalPanelsVisibility();

            if (_isPlaying)
            {
                RestartCurrentSegmentWithNewSettings();
            }
        }

        private void ChkExternalModel_Unchecked(object sender, RoutedEventArgs e)
        {
            if (LblLanguageTitle != null)
                LblLanguageTitle.Text = LocalizationManager.GetString("Panel_LanguageTitle");

            // Restaurar selector de idiomas disponibles y voz predeterminada del sistema
            LoadLanguagesAndDefaultVoice();

            // Mostrar nuevamente el selector de voz
            if (PanelVoiceSelector != null)
                PanelVoiceSelector.Visibility = Visibility.Visible;

            // Ocultar cargadores de modelos externos
            if (PanelPiperExterno != null)
                PanelPiperExterno.Visibility = Visibility.Collapsed;
            if (PanelVoiceStudioExterno != null)
                PanelVoiceStudioExterno.Visibility = Visibility.Collapsed;

            if (_isPlaying)
            {
                RestartCurrentSegmentWithNewSettings();
            }
        }

        private void CbLanguage_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // Si está en modo de modelo externo, alternar paneles según el modelo elegido
            if (ChkExternalModel?.IsChecked == true)
            {
                UpdateExternalPanelsVisibility();
                if (_isPlaying)
                {
                    RestartCurrentSegmentWithNewSettings();
                }
                return;
            }

            if (CbLanguage.SelectedItem is string selectedLang)
            {
                var voices = _voiceManager.GetVoicesForLanguage(selectedLang);
                CbVoices.ItemsSource = voices;
                SelectDefaultSystemVoice();

                if (_isPlaying)
                {
                    RestartCurrentSegmentWithNewSettings();
                }
            }
        }

        private void CbVoices_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_isPlaying)
            {
                RestartCurrentSegmentWithNewSettings();
            }
        }

        /// <summary>
        /// Aplica inmediatamente cualquier cambio de idioma, voz, modelo o configuración
        /// durante la reproducción activa sin necesidad de detener el proceso.
        /// </summary>
        private void RestartCurrentSegmentWithNewSettings()
        {
            if (!_isPlaying) return;

            if (_isPaused)
            {
                // Si está en pausa, al reanudar siempre se re-sintetiza el segmento actual
                _voiceManager.StopAudio();
                return;
            }

            // Forzar reinicio inmediato del segmento actual con las nuevas configuraciones
            _jumpRequested = true;
            _voiceManager.StopAudio();
        }

        /// <summary>
        /// Amortigua (debounce) cambios continuos en sliders (velocidad, tono, parámetros VoiceStudio)
        /// para aplicar el cambio a los 250ms de pausar el arrastre sin saturar la síntesis.
        /// </summary>
        private void OnSliderSettingChangedDebounced()
        {
            if (!_isPlaying) return;

            if (_sliderDebounceTimer == null)
            {
                _sliderDebounceTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(250)
                };
                _sliderDebounceTimer.Tick += (s, e) =>
                {
                    _sliderDebounceTimer.Stop();
                    RestartCurrentSegmentWithNewSettings();
                };
            }

            _sliderDebounceTimer.Stop();
            _sliderDebounceTimer.Start();
        }

        private void UpdateExternalPanelsVisibility()
        {
            string selected = CbLanguage.SelectedItem?.ToString() ?? "";
            bool isPiper = string.Equals(selected, PiperVoiceEngine.ExternalVoiceDisplayName, StringComparison.OrdinalIgnoreCase);
            bool isVoiceStudio = VoiceStudioApiEngine.IsVoiceStudioApiVoice(selected);

            if (PanelVoiceSelector != null)
                PanelVoiceSelector.Visibility = Visibility.Collapsed;

            if (PanelPiperExterno != null)
                PanelPiperExterno.Visibility = isPiper ? Visibility.Visible : Visibility.Collapsed;

            if (PanelVoiceStudioExterno != null)
                PanelVoiceStudioExterno.Visibility = isVoiceStudio ? Visibility.Visible : Visibility.Collapsed;
        }

        private void BtnBrowseOnnx_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Seleccionar modelo Piper (.onnx)",
                Filter = "Modelo ONNX (*.onnx)|*.onnx|Todos los archivos (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                _piperOnnxPath = dlg.FileName;
                LblOnnxPath.Text = System.IO.Path.GetFileName(_piperOnnxPath);
                LblOnnxPath.Foreground = new SolidColorBrush(Color.FromRgb(167, 139, 250)); // #a78bfa
                TryLoadExternalPiperModel();
            }
        }

        private void BtnBrowseJson_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "Seleccionar configuración Piper (.json)",
                Filter = "Configuración JSON (*.json)|*.json|Todos los archivos (*.*)|*.*",
                CheckFileExists = true
            };
            if (dlg.ShowDialog() == true)
            {
                _piperJsonPath = dlg.FileName;
                LblJsonPath.Text = System.IO.Path.GetFileName(_piperJsonPath);
                LblJsonPath.Foreground = new SolidColorBrush(Color.FromRgb(167, 139, 250)); // #a78bfa
                TryLoadExternalPiperModel();
            }
        }

        /// <summary>
        /// Cuando ambos archivos (.onnx y .json) estén seleccionados, intenta cargar
        /// el modelo externo en el motor Piper para que quede listo para síntesis.
        /// </summary>
        private void TryLoadExternalPiperModel()
        {
            if (string.IsNullOrEmpty(_piperOnnxPath) || string.IsNullOrEmpty(_piperJsonPath))
                return;

            try
            {
                _voiceManager.SetExternalPiperModel(_piperOnnxPath, _piperJsonPath);

                var successBrush = new SolidColorBrush(Color.FromRgb(52, 211, 153)); // #34d399
                LblOnnxPath.Foreground = successBrush;
                LblJsonPath.Foreground = successBrush;

                if (_isPlaying)
                {
                    RestartCurrentSegmentWithNewSettings();
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    $"Error al cargar el modelo Piper externo:\n{ex.Message}",
                    "Error de modelo", MessageBoxButton.OK, MessageBoxImage.Error);

                var errorBrush = new SolidColorBrush(Color.FromRgb(248, 113, 113)); // #f87171
                if (ex.Message.Contains("onnx", StringComparison.OrdinalIgnoreCase))
                    LblOnnxPath.Foreground = errorBrush;
                else
                    LblJsonPath.Foreground = errorBrush;
            }
        }

        private async void BtnConnectVoiceStudio_Click(object sender, RoutedEventArgs e)
        {
            string url = TxtVoiceStudioUrl.Text.Trim();
            if (string.IsNullOrEmpty(url))
            {
                MessageBox.Show("Por favor ingresa el enlace del API de VoiceStudio.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            BtnConnectVoiceStudio.IsEnabled = false;
            LblVoiceStudioStatus.Text = "Conectando al API...";
            LblVoiceStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36)); // Amarillo

            try
            {
                var profiles = await _voiceManager.FetchVoiceStudioProfilesAsync(url);
                CbVoiceStudioProfiles.ItemsSource = profiles;
                if (profiles.Count > 0)
                {
                    CbVoiceStudioProfiles.SelectedIndex = 0;
                    LblVoiceStudioStatus.Text = $"Conectado: {profiles.Count} perfil(es) disponible(s)";
                    LblVoiceStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153)); // Verde
                    _voiceManager.SetVoiceStudioConfig(url, profiles[0]);

                    if (_isPlaying)
                    {
                        RestartCurrentSegmentWithNewSettings();
                    }
                }
                else
                {
                    LblVoiceStudioStatus.Text = "Conectado, pero no devolvió perfiles.";
                    LblVoiceStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)); // Rojo
                }
            }
            catch (Exception ex)
            {
                LblVoiceStudioStatus.Text = "Error de conexión";
                LblVoiceStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113)); // Rojo
                MessageBox.Show($"Error al conectar con VoiceStudio API:\n{ex.Message}", "Error de conexión", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnConnectVoiceStudio.IsEnabled = true;
            }
        }

        private void CbVoiceStudioProfiles_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CbVoiceStudioProfiles.SelectedItem is string profile)
            {
                _voiceManager.SetVoiceStudioConfig(TxtVoiceStudioUrl.Text.Trim(), profile);

                if (_isPlaying)
                {
                    RestartCurrentSegmentWithNewSettings();
                }
            }
        }

        private void SliderVoiceStudio_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_voiceManager?.VoiceStudioEngine?.Settings == null) return;
            var s = _voiceManager.VoiceStudioEngine.Settings;

            if (SliderGuidanceScale != null && LblGuidanceScale != null)
            {
                s.GuidanceScale = (float)SliderGuidanceScale.Value;
                LblGuidanceScale.Text = $"{s.GuidanceScale:F1}";
            }
            if (SliderTShift != null && LblTShift != null)
            {
                s.TShift = (float)SliderTShift.Value;
                LblTShift.Text = $"{s.TShift:F2}";
            }
            if (SliderPosTemp != null && LblPosTemp != null)
            {
                s.PositionTemperature = (float)SliderPosTemp.Value;
                LblPosTemp.Text = $"{s.PositionTemperature:F1}";
            }
            if (SliderClassTemp != null && LblClassTemp != null)
            {
                s.ClassTemperature = (float)SliderClassTemp.Value;
                LblClassTemp.Text = $"{s.ClassTemperature:F1}";
            }
            if (SliderLayerPenalty != null && LblLayerPenalty != null)
            {
                s.LayerPenaltyFactor = (float)SliderLayerPenalty.Value;
                LblLayerPenalty.Text = $"{s.LayerPenaltyFactor:F1}";
            }
            if (SliderNumStep != null && LblNumStep != null)
            {
                s.NumStep = (int)SliderNumStep.Value;
                LblNumStep.Text = $"{s.NumStep}";
            }

            if (_isPlaying)
            {
                OnSliderSettingChangedDebounced();
            }
        }

        private void ChkVoiceStudio_Changed(object sender, RoutedEventArgs e)
        {
            if (_voiceManager?.VoiceStudioEngine?.Settings == null) return;
            var s = _voiceManager.VoiceStudioEngine.Settings;

            if (ChkBalanceVolume != null) s.BalanceVolume = ChkBalanceVolume.IsChecked == true;
            if (ChkDenoise != null) s.Denoise = ChkDenoise.IsChecked == true;
            if (ChkPostprocess != null) s.PostprocessOutput = ChkPostprocess.IsChecked == true;

            if (_isPlaying)
            {
                RestartCurrentSegmentWithNewSettings();
            }
        }

        private string GetCurrentSelectedVoice()
        {
            if (ChkExternalModel?.IsChecked == true)
            {
                return CbLanguage.SelectedItem?.ToString() ?? "";
            }
            return CbVoices.SelectedItem?.ToString() ?? "";
        }

        private string GetCurrentSelectedLanguage()
        {
            if (ChkExternalModel?.IsChecked == true)
            {
                string selected = CbLanguage.SelectedItem?.ToString() ?? "";
                if (VoiceStudioApiEngine.IsVoiceStudioApiVoice(selected))
                {
                    return _voiceManager.VoiceStudioEngine.Settings.Language;
                }
                return "";
            }
            return CbLanguage.SelectedItem?.ToString() ?? "es-ES";
        }

        private bool ValidateReadyToSynthesize()
        {
            if (ChkExternalModel?.IsChecked == true)
            {
                string selected = CbLanguage.SelectedItem?.ToString() ?? "";
                if (string.Equals(selected, PiperVoiceEngine.ExternalVoiceDisplayName, StringComparison.OrdinalIgnoreCase))
                {
                    if (!_voiceManager.HasExternalPiperModel)
                    {
                        MessageBox.Show(
                            "Para usar 'Pipper (Externo)' debes cargar primero un archivo .onnx y su .json de configuración.",
                            "Modelo no cargado", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return false;
                    }
                }
                else if (VoiceStudioApiEngine.IsVoiceStudioApiVoice(selected))
                {
                    if (!_voiceManager.HasVoiceStudioConfig)
                    {
                        MessageBox.Show(
                            "Para usar 'VoiceStudio Api (Externo)' debes ingresar el enlace, presionar 'Cargar' y seleccionar un perfil disponible.",
                            "API no configurada", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return false;
                    }
                }
            }
            return true;
        }

        private void SliderSpeed_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (LblSpeed != null) LblSpeed.Text = $"{e.NewValue:F1}x";
            if (_isPlaying)
            {
                OnSliderSettingChangedDebounced();
            }
        }

        private void SliderPitch_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (LblPitch != null) LblPitch.Text = $"{e.NewValue:F1}";
            if (_isPlaying)
            {
                OnSliderSettingChangedDebounced();
            }
        }

        private void SliderVolume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (LblVolume != null)
            {
                int volPercent = (int)e.NewValue;
                LblVolume.Text = $"{volPercent}%";
                _voiceManager?.SetVolume((float)(e.NewValue / 100.0));
            }
        }

        // ─── Control de Modelo de Emociones ───────────────────────────────────────────

        private void ChkUseDefaultEmotionModel_Changed(object sender, RoutedEventArgs e)
        {
            bool usarPorDefecto = ChkUseDefaultEmotionModel?.IsChecked == true;

            if (PanelCustomEmotionModel != null)
                PanelCustomEmotionModel.Visibility = usarPorDefecto ? Visibility.Collapsed : Visibility.Visible;

            if (usarPorDefecto)
            {
                EmotionAnalyzer.LoadDefaultSpanishModel();

                if (LblEmotionModelStatus != null)
                {
                    LblEmotionModelStatus.Text = $"✅ Español por defecto ({EmotionAnalyzer.ActiveEmotionsCount} emociones cargadas)";
                    LblEmotionModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                }
            }
        }

        private void BtnLoadEmotionModel_Click(object sender, RoutedEventArgs e)
        {
            var dialogo = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Seleccionar archivo de emociones",
                Filter = "Archivos JSON de emociones (*.json)|*.json",
                CheckFileExists = true
            };

            if (dialogo.ShowDialog() == true)
            {
                string ruta = dialogo.FileName;

                if (TxtEmotionModelPath != null)
                    TxtEmotionModelPath.Text = ruta;

                if (LblEmotionModelStatus != null)
                {
                    LblEmotionModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
                    LblEmotionModelStatus.Text = "⏳ Validando archivo...";
                }

                bool cargadoOk = EmotionAnalyzer.LoadFromJsonFile(ruta, out string mensajeError);

                if (LblEmotionModelStatus != null)
                {
                    if (cargadoOk)
                    {
                        LblEmotionModelStatus.Text = $"✅ {EmotionAnalyzer.ActiveLanguageName} ({EmotionAnalyzer.ActiveEmotionsCount} emociones cargadas)";
                        LblEmotionModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
                    }
                    else
                    {
                        LblEmotionModelStatus.Text = $"❌ {mensajeError}";
                        LblEmotionModelStatus.Foreground = new SolidColorBrush(Color.FromRgb(248, 113, 113));

                        // Restaurar al modelo por defecto si el archivo no es válido
                        EmotionAnalyzer.LoadDefaultSpanishModel();

                        if (ChkUseDefaultEmotionModel != null)
                            ChkUseDefaultEmotionModel.IsChecked = true;
                    }
                }
            }
        }

        private void RtbInput_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_isHighlighting) return;

            if (_isPlaying)
            {
                _isPlaying = false;
                _playbackCts?.Cancel();
                _voiceManager.StopAudio();
                ResetToNeutralState();
            }
            else
            {
                _fullPlainText = GetPlainTextFromRichTextBox();
                UpdateCharCount();
            }
        }

        private void UpdateCharCount()
        {
            if (LblCharCount != null)
            {
                LblCharCount.Text = LocalizationManager.Format("Editor_CharCount", _fullPlainText.Length);
            }

            if (LblEditorPlaceholder != null)
            {
                LblEditorPlaceholder.Visibility = string.IsNullOrEmpty(_fullPlainText)
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            }
        }

        private async void BtnPlay_Click(object sender, RoutedEventArgs e)
        {
            if (_isPlaying && _isPaused)
            {
                // Al reanudar desde pausa, siempre reiniciar el segmento en el que se quedó
                _isPaused = false;
                BtnPause.Content = "⏸";
                _jumpRequested = true;
                _voiceManager.StopAudio();
                UpdateEditorFooterButtonsState();
                return;
            }

            if (!ValidateReadyToSynthesize()) return;

            _fullPlainText = GetPlainTextFromRichTextBox();
            if (string.IsNullOrWhiteSpace(_fullPlainText))
            {
                MessageBox.Show("Por favor, ingresa texto para sintetizar.", "Aviso", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _segments = EmotionAnalyzer.SegmentAndAnalyze(_fullPlainText);
            if (_segments.Count == 0) return;

            // Si había un bucle de reproducción anterior terminando (tras Stop o edición), cancelarlo y esperarlo
            // antes de iniciar uno nuevo para evitar accesos simultáneos a archivos temporales.
            if (_playbackTask != null && !_playbackTask.IsCompleted)
            {
                BtnPlay.IsEnabled = false;
                try
                {
                    _playbackCts?.Cancel();
                    _voiceManager.StopAudio();
                    await _playbackTask;
                }
                catch { }
                finally
                {
                    BtnPlay.IsEnabled = true;
                }
            }

            _playbackCts?.Dispose();
            var cts = new CancellationTokenSource();
            _playbackCts = cts;

            _isPlaying = true;
            _currentSegmentIndex = 0;
            _jumpRequested = false;

            BtnPlay.Visibility = Visibility.Collapsed;
            PanelPauseStop.Visibility = Visibility.Visible;
            _isPaused = false;
            UpdateEditorFooterButtonsState();

            _playbackTask = PlaySegmentsLoop(cts, cts.Token);
            await _playbackTask;
        }

        private async Task PlaySegmentsLoop(CancellationTokenSource sessionCts, CancellationToken token)
        {
            int segmentsPlayedCount = 0;
            string? previousTempPath = null;

            try
            {
                Directory.CreateDirectory(TempAudioDir);

                while (_currentSegmentIndex < _segments.Count && _isPlaying && !token.IsCancellationRequested)
                {
                    _jumpRequested = false;
                    int activeIndex = _currentSegmentIndex;
                    var segment = _segments[activeIndex];

                    if (string.IsNullOrWhiteSpace(segment.Text))
                    {
                        _currentSegmentIndex++;
                        continue;
                    }

                    if (!ValidateReadyToSynthesize())
                    {
                        _isPlaying = false;
                        break;
                    }

                    string selectedLang = GetCurrentSelectedLanguage();
                    string selectedVoice = GetCurrentSelectedVoice();
                    float speed = (float)SliderSpeed.Value;
                    float pitch = (float)SliderPitch.Value;
                    float volume = (float)(SliderVolume.Value / 100.0);

                    LblEmotionEmoji.Text = segment.Emoji;
                    LblEmotionName.Text = segment.Emotion;

                    if (segment.HasTransition)
                    {
                        BadgeTransition.Visibility = Visibility.Visible;
                        BadgeTransition.ToolTip = $"Transición ({segment.Transition.TransitionType}): {segment.Transition.FromEmotion} ({segment.Transition.FromEmoji}) ➔ {segment.Transition.ToEmotion} ({segment.Transition.ToEmoji})";
                    }
                    else
                    {
                        BadgeTransition.Visibility = Visibility.Collapsed;
                    }

                    HighlightSegment(activeIndex);

                    // Liberar el reproductor de audio antes de sintetizar y eliminar el archivo temporal anterior
                    _voiceManager.StopAudio();
                    if (!string.IsNullOrEmpty(previousTempPath))
                    {
                        try { if (File.Exists(previousTempPath)) File.Delete(previousTempPath); } catch { }
                        previousTempPath = null;
                    }

                    // Usar un nombre único por síntesis en la carpeta temporal del sistema para evitar colisiones de bloqueo
                    int fileId = Interlocked.Increment(ref _tempFileCounter);
                    string tempPath = Path.Combine(TempAudioDir, $"segment_{fileId}.wav");
                    previousTempPath = tempPath;

                    await _voiceManager.SynthesizeSpeechAsync(segment.Text, tempPath, selectedVoice, selectedLang, speed, pitch, volume);

                    if (!_isPlaying || token.IsCancellationRequested) break;
                    if (_jumpRequested) continue;

                    // Asegurar que el texto resaltado esté visible justo antes de comenzar a reproducir
                    ScrollActiveSegmentIntoView(activeIndex);

                    _voiceManager.PlayAudio(tempPath, volume);

                    try
                    {
                        await Task.Delay(250, token);
                        while (_voiceManager.IsPlaying && !_isPaused && _isPlaying && !_jumpRequested && !token.IsCancellationRequested)
                        {
                            // Mantener el texto resaltado visible de forma continua durante la reproducción
                            ScrollActiveSegmentIntoView(activeIndex);
                            await Task.Delay(150, token);
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }

                    if (!_isPlaying || token.IsCancellationRequested) break;

                    if (_jumpRequested)
                    {
                        continue;
                    }

                    if (_isPaused)
                    {
                        try
                        {
                            while (_isPaused && _isPlaying && !_jumpRequested && !token.IsCancellationRequested)
                            {
                                await Task.Delay(100, token);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        if (!_isPlaying || token.IsCancellationRequested) break;
                        // Al reanudar tras una pausa, reiniciar el mismo segmento en el que se quedó
                        continue;
                    }

                    _currentSegmentIndex++;
                    segmentsPlayedCount++;

                    // Cada 25 segmentos en sesiones prolongadas, optimizar la recolección de memoria
                    if (segmentsPlayedCount % 25 == 0)
                    {
                        GC.Collect(1, GCCollectionMode.Optimized);
                    }
                }
            }
            finally
            {
                _voiceManager.StopAudio();
                if (ReferenceEquals(_playbackCts, sessionCts))
                {
                    ResetToNeutralState();
                }
                CleanupTempSegmentFiles();
            }
        }

        private void HighlightSegment(int activeIndex)
        {
            _isHighlighting = true;
            bool wasUndo = RtbInput.IsUndoEnabled;
            RtbInput.IsUndoEnabled = false;
            var svBefore = FindVisualChild<ScrollViewer>(RtbInput);
            double savedScrollOffset = svBefore?.VerticalOffset ?? 0;

            try
            {
                RtbInput.Document.Blocks.Clear();
                Paragraph p = new Paragraph();

                int cursor = 0;
                int textLength = _fullPlainText.Length;

                for (int i = 0; i < _segments.Count; i++)
                {
                    var seg = _segments[i];

                    if (seg.StartIndex > cursor && cursor < textLength)
                    {
                        int gapLength = Math.Min(seg.StartIndex - cursor, textLength - cursor);
                        string gapText = _fullPlainText.Substring(cursor, gapLength);
                        AppendTextWithLineBreaks(p, gapText, null, NormalForeground, null);
                        cursor = seg.StartIndex;
                    }

                    bool isActive = (i == activeIndex);
                    Brush? bg = isActive ? ActiveBackground : null;
                    Brush fg = isActive ? ActiveForeground : NormalForeground;
                    FontWeight fw = isActive ? FontWeights.Bold : FontWeights.Normal;

                    AppendTextWithLineBreaks(p, seg.Text, bg, fg, i, fw);
                    cursor = Math.Max(cursor, seg.StartIndex + seg.Length);
                }

                if (cursor < textLength)
                {
                    string trailingText = _fullPlainText.Substring(cursor);
                    AppendTextWithLineBreaks(p, trailingText, null, NormalForeground, null);
                }

                RtbInput.Document.Blocks.Add(p);

                if (_autoScrollEnabled)
                {
                    // Desplazar automáticamente el scroll hacia el segmento activo
                    ScrollActiveSegmentIntoView(activeIndex);
                }
                else if (svBefore != null)
                {
                    // Si el seguimiento está desactivado, conservar la posición manual del scroll
                    Dispatcher.InvokeAsync(() =>
                    {
                        try
                        {
                            var svAfter = FindVisualChild<ScrollViewer>(RtbInput);
                            svAfter?.ScrollToVerticalOffset(savedScrollOffset);
                        }
                        catch { }
                    }, System.Windows.Threading.DispatcherPriority.Loaded);
                }
            }
            finally
            {
                RtbInput.IsUndoEnabled = wasUndo;
                _isHighlighting = false;
            }
        }

        /// <summary>
        /// Asegura que el segmento resaltado activo quede completamente visible en el RichTextBox,
        /// moviendo el scroll automáticamente si el texto se encuentra fuera del viewport.
        /// </summary>
        private void ScrollActiveSegmentIntoView(int activeIndex, bool force = false)
        {
            if (!force && !_autoScrollEnabled) return;

            Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var p = RtbInput.Document.Blocks.OfType<Paragraph>().FirstOrDefault();
                    if (p == null) return;

                    var activeRun = p.Inlines.OfType<Run>().FirstOrDefault(r => r.Tag is int idx && idx == activeIndex);
                    if (activeRun == null) return;

                    // 1. BringIntoView directo en el elemento del FlowDocument
                    activeRun.BringIntoView();

                    // 2. Control preciso y garantizado con el ScrollViewer interno del RichTextBox
                    var sv = FindVisualChild<ScrollViewer>(RtbInput);
                    if (sv != null)
                    {
                        Rect rect = activeRun.ContentStart.GetCharacterRect(LogicalDirection.Forward);

                        // Si la posición superior o inferior del texto resaltado está fuera del viewport
                        if (force || rect.Top < 15 || rect.Bottom > (sv.ViewportHeight - 25))
                        {
                            // Centrar el texto activo en el tercio superior de la vista
                            double targetOffset = sv.VerticalOffset + rect.Top - (sv.ViewportHeight / 3.0);
                            targetOffset = Math.Clamp(targetOffset, 0, sv.ScrollableHeight);
                            sv.ScrollToVerticalOffset(targetOffset);
                        }
                    }
                }
                catch { }
            }, System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
        {
            if (parent == null) return null;
            int childrenCount = VisualTreeHelper.GetChildrenCount(parent);
            for (int i = 0; i < childrenCount; i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T typedChild)
                    return typedChild;

                var childOfChild = FindVisualChild<T>(child);
                if (childOfChild != null)
                    return childOfChild;
            }
            return null;
        }

        private static bool IsClickOnScrollBar(object? source)
        {
            try
            {
                // 1. Si es un elemento del FlowDocument (Run, Paragraph, Span, etc.), es texto, no ScrollBar
                if (source is FrameworkContentElement)
                    return false;

                // 2. Solo los controles visuales (Thumb, Track, RepeatButton, ScrollBar) se inspeccionan
                if (source is Visual visual)
                {
                    DependencyObject? current = visual;
                    while (current != null)
                    {
                        if (current is System.Windows.Controls.Primitives.ScrollBar ||
                            current is System.Windows.Controls.Primitives.Thumb ||
                            current is System.Windows.Controls.Primitives.Track ||
                            current is System.Windows.Controls.Primitives.RepeatButton)
                        {
                            return true;
                        }

                        // VisualTreeHelper.GetParent solo es válido para Visual o Visual3D
                        if (current is Visual v)
                            current = VisualTreeHelper.GetParent(v);
                        else
                            break;
                    }
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        private void RtbInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Si el clic fue en la barra de scroll (thumb, track o botones), no interceptar
            // para permitir arrastrar o hacer clic en el scroll sin pausar o saltar segmento
            if (IsClickOnScrollBar(e.OriginalSource))
            {
                return;
            }

            if (_isPlaying && _segments.Count > 0)
            {
                Point mousePos = e.GetPosition(RtbInput);
                TextPointer pointer = RtbInput.GetPositionFromPoint(mousePos, true);
                if (pointer != null)
                {
                    int targetIndex = -1;

                    if (pointer.Parent is Run directRun && directRun.Tag is int tagIdx)
                    {
                        targetIndex = tagIdx;
                    }
                    else
                    {
                        var adjacentRun = pointer.GetAdjacentElement(LogicalDirection.Forward) as Run
                                          ?? pointer.GetAdjacentElement(LogicalDirection.Backward) as Run;
                        if (adjacentRun?.Tag is int adjIdx)
                        {
                            targetIndex = adjIdx;
                        }
                    }

                    if (targetIndex < 0 || targetIndex >= _segments.Count)
                    {
                        TextRange rangeToPointer = new TextRange(RtbInput.Document.ContentStart, pointer);
                        int charOffset = rangeToPointer.Text.Length;

                        int minDistance = int.MaxValue;
                        targetIndex = 0;

                        for (int i = 0; i < _segments.Count; i++)
                        {
                            int start = _segments[i].StartIndex;
                            int end = start + _segments[i].Length;

                            if (charOffset >= start && charOffset <= end)
                            {
                                targetIndex = i;
                                break;
                            }

                            int distance = Math.Min(Math.Abs(charOffset - start), Math.Abs(charOffset - end));
                            if (distance < minDistance)
                            {
                                minDistance = distance;
                                targetIndex = i;
                            }
                        }
                    }

                    _currentSegmentIndex = targetIndex;
                    _jumpRequested = true;
                    _voiceManager.StopAudio();

                    if (_isPaused)
                    {
                        _isPaused = false;
                        BtnPause.Content = "⏸";
                    }

                    e.Handled = true;
                }
            }
        }

        private void BtnPause_Click(object sender, RoutedEventArgs e)
        {
            if (!_isPaused)
            {
                _voiceManager.PauseAudio();
                _isPaused = true;
                BtnPause.Content = "▶";
                UpdateEditorFooterButtonsState();
            }
            else
            {
                // Al reanudar tras una pausa, reiniciar la reproducción en el segmento en el que se quedó
                _isPaused = false;
                BtnPause.Content = "⏸";
                _jumpRequested = true;
                _voiceManager.StopAudio();
                UpdateEditorFooterButtonsState();
            }
        }

        private void BtnStop_Click(object sender, RoutedEventArgs e)
        {
            _isPlaying = false;
            _playbackCts?.Cancel();
            _voiceManager.StopAudio();
            ResetToNeutralState();
        }

        private void ResetToNeutralState()
        {
            _isPlaying = false;
            _isPaused = false;
            _jumpRequested = false;
            _sliderDebounceTimer?.Stop();
            _currentSegmentIndex = 0;

            Dispatcher.Invoke(() =>
            {
                PanelPauseStop.Visibility = Visibility.Collapsed;
                BtnPlay.Visibility = Visibility.Visible;
                BtnPause.Content = "⏸";
                LblEmotionEmoji.Text = "😐";
                LblEmotionName.Text = LocalizationManager.GetString("Header_Emotion_Neutral");
                BadgeTransition.Visibility = Visibility.Collapsed;

                _isHighlighting = true;
                bool wasUndo = RtbInput.IsUndoEnabled;
                RtbInput.IsUndoEnabled = false;
                try
                {
                    RtbInput.Document.Blocks.Clear();
                    Paragraph p = new Paragraph();
                    AppendTextWithLineBreaks(p, _fullPlainText, null, Brushes.White, null);
                    RtbInput.Document.Blocks.Add(p);
                }
                finally
                {
                    RtbInput.IsUndoEnabled = wasUndo;
                    _isHighlighting = false;
                }

                UpdateEditorFooterButtonsState();
            });

            CleanupTempSegmentFiles();
        }

        /// <summary>
        /// Sincroniza el estado habilitado/deshabilitado de los botones inferiores del panel derecho:
        /// - Ubicar segmento: solo habilitado cuando el seguimiento automático está desactivado.
        /// - Liberar memoria y Limpiar texto: solo habilitados cuando no se reproduce ni está en pausa.
        /// </summary>
        private void UpdateEditorFooterButtonsState()
        {
            bool canModifyOrFree = !_isPlaying && !_isPaused;
            if (BtnLocateSegment != null) BtnLocateSegment.IsEnabled = !_autoScrollEnabled;
            if (BtnClearMemory != null) BtnClearMemory.IsEnabled = canModifyOrFree;
            if (BtnClearText != null) BtnClearText.IsEnabled = canModifyOrFree;
        }

        private void BtnToggleAutoScroll_Click(object sender, RoutedEventArgs e)
        {
            _autoScrollEnabled = BtnToggleAutoScroll?.IsChecked == true;
            UpdateEditorFooterButtonsState();

            if (_autoScrollEnabled && _isPlaying && _segments.Count > 0 && _currentSegmentIndex < _segments.Count)
            {
                ScrollActiveSegmentIntoView(_currentSegmentIndex, force: true);
            }
        }

        private void BtnLocateSegment_Click(object sender, RoutedEventArgs e)
        {
            if (_autoScrollEnabled) return;

            if (_segments.Count > 0 && _currentSegmentIndex >= 0 && _currentSegmentIndex < _segments.Count)
            {
                ScrollActiveSegmentIntoView(_currentSegmentIndex, force: true);
            }
        }

        private void BtnClearMemory_Click(object sender, RoutedEventArgs e)
        {
            if (_isPlaying || _isPaused) return;

            CleanupTempSegmentFiles();
            _segments.Clear();

            // Limpiar el historial interno de deshacer (Undo) del RichTextBox sin borrar el texto visible
            bool wasUndo = RtbInput.IsUndoEnabled;
            RtbInput.IsUndoEnabled = false;
            RtbInput.IsUndoEnabled = wasUndo;

            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect();

            MessageBox.Show(
                LocalizationManager.GetString("Msg_MemoryFreed"),
                LocalizationManager.GetString("Msg_SuccessTitle"),
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }

        private void BtnClearText_Click(object sender, RoutedEventArgs e)
        {
            if (_isPlaying || _isPaused) return;

            _isHighlighting = true;
            bool wasUndo = RtbInput.IsUndoEnabled;
            RtbInput.IsUndoEnabled = false;
            try
            {
                RtbInput.Document.Blocks.Clear();
                RtbInput.Document.Blocks.Add(new Paragraph());
                _fullPlainText = string.Empty;
                _segments.Clear();
                UpdateCharCount();
            }
            finally
            {
                RtbInput.IsUndoEnabled = wasUndo;
                _isHighlighting = false;
            }
        }

        /// <summary>
        /// Elimina los archivos de audio temporales residuales generados durante la síntesis y reproducción.
        /// </summary>
        private static void CleanupTempSegmentFiles()
        {
            try
            {
                if (Directory.Exists(TempAudioDir))
                {
                    foreach (var file in Directory.EnumerateFiles(TempAudioDir, "segment_*.wav"))
                    {
                        try { File.Delete(file); } catch { }
                    }
                }

                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                foreach (var file in Directory.EnumerateFiles(baseDir, "segment_*.wav"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// Restaura todos los controles y parámetros del panel izquierdo a sus valores iniciales por defecto
        /// en cualquier momento, seleccionando el idioma y voz predeterminados del sistema operativo.
        /// </summary>
        private void BtnResetSettings_Click(object sender, RoutedEventArgs e)
        {
            // 1. Desmarcar selector de modelos externos para volver al modo nativo
            if (ChkExternalModel != null && ChkExternalModel.IsChecked == true)
            {
                ChkExternalModel.IsChecked = false;
            }

            // 2. Limpiar rutas y estados de modelos Piper externos
            _piperOnnxPath = string.Empty;
            _piperJsonPath = string.Empty;
            if (LblOnnxPath != null)
            {
                LblOnnxPath.Text = LocalizationManager.GetString("Piper_NoFile");
                LblOnnxPath.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
            if (LblJsonPath != null)
            {
                LblJsonPath.Text = LocalizationManager.GetString("Piper_NoFile");
                LblJsonPath.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }

            // 3. Restablecer controles de conexión a VoiceStudio API
            if (TxtVoiceStudioUrl != null)
                TxtVoiceStudioUrl.Text = "http://localhost:3900";
            if (LblVoiceStudioStatus != null)
            {
                LblVoiceStudioStatus.Text = LocalizationManager.GetString("VoiceStudio_Status_Disconnected");
                LblVoiceStudioStatus.Foreground = new SolidColorBrush(Color.FromRgb(100, 116, 139));
            }
            if (CbVoiceStudioProfiles != null)
                CbVoiceStudioProfiles.ItemsSource = null;

            // Restablecer parámetros acústicos de VoiceStudio
            if (SliderGuidanceScale != null) SliderGuidanceScale.Value = 2.0;
            if (SliderTShift != null) SliderTShift.Value = 0.10;
            if (SliderPosTemp != null) SliderPosTemp.Value = 5.0;
            if (SliderClassTemp != null) SliderClassTemp.Value = 0.0;
            if (SliderLayerPenalty != null) SliderLayerPenalty.Value = 5.0;
            if (SliderNumStep != null) SliderNumStep.Value = 16;
            if (ChkBalanceVolume != null) ChkBalanceVolume.IsChecked = true;
            if (ChkDenoise != null) ChkDenoise.IsChecked = true;
            if (ChkPostprocess != null) ChkPostprocess.IsChecked = true;

            // 4. Restablecer sliders de velocidad, tono y volumen a valores estándar
            if (SliderSpeed != null) SliderSpeed.Value = 1.0;
            if (SliderPitch != null) SliderPitch.Value = 1.0;
            if (SliderVolume != null) SliderVolume.Value = 100;

            // 5. Restablecer análisis de emociones al modelo por defecto en español
            if (ChkUseDefaultEmotionModel != null)
                ChkUseDefaultEmotionModel.IsChecked = true;
            if (PanelCustomEmotionModel != null)
                PanelCustomEmotionModel.Visibility = Visibility.Collapsed;
            if (TxtEmotionModelPath != null)
                TxtEmotionModelPath.Text = LocalizationManager.GetString("Emotion_NoFile");
            if (LblEmotionModelStatus != null)
                LblEmotionModelStatus.Text = "";
            EmotionAnalyzer.LoadDefaultSpanishModel();

            // 6. Recargar y seleccionar idioma y voz por defecto del sistema operativo
            LoadLanguagesAndDefaultVoice();

            // 7. Si hay reproducción activa en este momento, reanudar de inmediato con los ajustes restablecidos
            if (_isPlaying)
            {
                RestartCurrentSegmentWithNewSettings();
            }
        }

        private async void BtnDownloadAudio_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateReadyToSynthesize()) return;

            string text = GetPlainTextFromRichTextBox();
            if (string.IsNullOrWhiteSpace(text))
            {
                MessageBox.Show(
                    LocalizationManager.GetString("Msg_InputEmpty"),
                    LocalizationManager.GetString("Msg_WarningTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            SaveFileDialog saveFileDialog = new SaveFileDialog
            {
                Filter = LocalizationManager.GetString("Msg_SaveAudioFilter"),
                FileName = $"vnarrator_audio_{DateTime.Now:yyyyMMdd_HHmmss}.wav",
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            };

            if (saveFileDialog.ShowDialog() == true)
            {
                try
                {
                    string selectedLang = GetCurrentSelectedLanguage();
                    string selectedVoice = GetCurrentSelectedVoice();
                    float speed = (float)SliderSpeed.Value;
                    float pitch = (float)SliderPitch.Value;
                    float volume = (float)(SliderVolume.Value / 100.0);

                    await _voiceManager.SynthesizeSpeechAsync(text, saveFileDialog.FileName, selectedVoice, selectedLang, speed, pitch, volume);
                    MessageBox.Show(
                        LocalizationManager.Format("Msg_DownloadSuccess", saveFileDialog.FileName),
                        LocalizationManager.GetString("Msg_SuccessTitle"),
                        MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (Exception ex)
                {
                    MessageBox.Show(
                        LocalizationManager.Format("Msg_DownloadError", ex.Message),
                        LocalizationManager.GetString("Msg_ErrorTitle"),
                        MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }

        private async void BtnSegmentedDownload_Click(object sender, RoutedEventArgs e)
        {
            if (!ValidateReadyToSynthesize()) return;

            string text = GetPlainTextFromRichTextBox();
            if (string.IsNullOrWhiteSpace(text))
            {
                MessageBox.Show(
                    LocalizationManager.GetString("Msg_InputEmpty"),
                    LocalizationManager.GetString("Msg_WarningTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var folderDialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = LocalizationManager.GetString("Msg_SelectFolderTitle"),
                InitialDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
                Multiselect = false,
            };

            if (folderDialog.ShowDialog() != true) return;

            string outputFolder = folderDialog.FolderName;
            string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");

            var segments = EmotionAnalyzer.SegmentAndAnalyze(text);
            if (segments.Count == 0) return;

            string selectedLang = GetCurrentSelectedLanguage();
            string selectedVoice = GetCurrentSelectedVoice();
            float speed = (float)SliderSpeed.Value;
            float pitch = (float)SliderPitch.Value;

            BtnSegmentedDownload.IsEnabled = false;
            BtnDownloadAudio.IsEnabled = false;
            if (BtnResetSettings != null) BtnResetSettings.IsEnabled = false;

            try
            {
                var jsonEntries = new List<object>();

                for (int i = 0; i < segments.Count; i++)
                {
                    var seg = segments[i];
                    string fileName = $"segment_{i + 1:D3}_{timestamp}.wav";
                    string filePath = Path.Combine(outputFolder, fileName);

                    await _voiceManager.SynthesizeSpeechAsync(seg.Text.Trim(), filePath, selectedVoice, selectedLang, speed, pitch, (float)(SliderVolume.Value / 100.0));

                    jsonEntries.Add(new
                    {
                        index = i + 1,
                        file = fileName,
                        text = seg.Text.Trim(),
                        emotion = seg.Emotion,
                        emoji = seg.Emoji,
                        primary_emotion = seg.PrimaryEmotion,
                        primary_emoji = seg.PrimaryEmoji,
                        base_emotion = seg.BaseEmotion,
                        modifier = seg.Modifier,
                        has_transition = seg.HasTransition,
                        transition = seg.HasTransition ? new
                        {
                            from = seg.Transition.FromEmotion,
                            from_emoji = seg.Transition.FromEmoji,
                            to = seg.Transition.ToEmotion,
                            to_emoji = seg.Transition.ToEmoji,
                            transition_type = seg.Transition.TransitionType,
                            description = seg.Transition.DescriptionWithEmoji
                        } : null,
                        sub_segments = seg.SubEmotions.Select(sub => new
                        {
                            part = sub.PartIndex,
                            text = sub.Text,
                            emotion = sub.Emotion,
                            base_emotion = sub.BaseEmotion,
                            modifier = sub.Modifier,
                            emoji = sub.Emoji,
                            relative_start_index = sub.RelativeStartIndex,
                            length = sub.Length
                        }).ToList(),
                        startIndex = seg.StartIndex,
                        length = seg.Length
                    });
                }

                string jsonPath = Path.Combine(outputFolder, $"segments_{timestamp}.json");
                string jsonContent = JsonSerializer.Serialize(jsonEntries, new JsonSerializerOptions { WriteIndented = true });
                await File.WriteAllTextAsync(jsonPath, jsonContent);

                MessageBox.Show(
                    LocalizationManager.Format("Msg_SegmentedExportSuccess", segments.Count, outputFolder),
                    LocalizationManager.GetString("Msg_SegmentedExportTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show(
                    LocalizationManager.Format("Msg_DownloadError", ex.Message),
                    LocalizationManager.GetString("Msg_ErrorTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                BtnSegmentedDownload.IsEnabled = true;
                BtnDownloadAudio.IsEnabled = true;
                if (BtnResetSettings != null) BtnResetSettings.IsEnabled = true;
            }
        }

        #region Atajos de Teclado y Control de Menú

        /// <summary>
        /// Maneja los atajos globales de teclado para búsqueda y reemplazo estilo Notepad.
        /// </summary>
        private void Window_KeyDown(object sender, KeyEventArgs e)
        {
            // Ctrl + F: Abrir ventana de búsqueda
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
            {
                OpenFindReplaceDialog(isReplaceMode: false);
                e.Handled = true;
            }
            // Ctrl + H: Abrir ventana de reemplazo
            else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.H)
            {
                OpenFindReplaceDialog(isReplaceMode: true);
                e.Handled = true;
            }
            // F3 / Shift + F3: Buscar siguiente / anterior
            else if (e.Key == Key.F3)
            {
                bool isShift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
                if (isShift)
                {
                    MenuFindPrev_Click(sender, e);
                }
                else
                {
                    MenuFindNext_Click(sender, e);
                }
                e.Handled = true;
            }
        }

        #endregion

        #region Menú Idioma de la Interfaz (Localización i18n)

        private void MenuLangSpanish_Click(object sender, RoutedEventArgs e)
        {
            LocalizationManager.SetLanguage("es");
            ApplyLanguageToUI();
        }

        private void MenuLangEnglish_Click(object sender, RoutedEventArgs e)
        {
            LocalizationManager.SetLanguage("en");
            ApplyLanguageToUI();
        }

        private void MenuLangChinese_Click(object sender, RoutedEventArgs e)
        {
            LocalizationManager.SetLanguage("zh");
            ApplyLanguageToUI();
        }

        private void MenuLangRussian_Click(object sender, RoutedEventArgs e)
        {
            LocalizationManager.SetLanguage("ru");
            ApplyLanguageToUI();
        }

        /// <summary>
        /// Aplica la traducción completa a todos los textos, títulos, menús, etiquetas y tooltips del sistema.
        /// No modifica en ningún momento el idioma seleccionado en el selector de voz del motor TTS.
        /// </summary>
        private void ApplyLanguageToUI()
        {
            Title = LocalizationManager.GetString("Header_AppTitle");

            // Menús
            if (MenuIdiomaRoot != null) MenuIdiomaRoot.Header = LocalizationManager.GetString("Menu_Language");
            if (MenuLangEs != null) MenuLangEs.Header = LocalizationManager.GetString("Menu_Language_Es");
            if (MenuLangEn != null) MenuLangEn.Header = LocalizationManager.GetString("Menu_Language_En");
            if (MenuLangZh != null) MenuLangZh.Header = LocalizationManager.GetString("Menu_Language_Zh");
            if (MenuLangRu != null) MenuLangRu.Header = LocalizationManager.GetString("Menu_Language_Ru");

            UpdateLanguageMenuCheckmarks();

            if (MenuEdicionRoot != null) MenuEdicionRoot.Header = LocalizationManager.GetString("Menu_Edit");
            if (MenuFind != null) MenuFind.Header = LocalizationManager.GetString("Menu_Edit_Find");
            if (MenuFindNext != null) MenuFindNext.Header = LocalizationManager.GetString("Menu_Edit_FindNext");
            if (MenuFindPrev != null) MenuFindPrev.Header = LocalizationManager.GetString("Menu_Edit_FindPrev");
            if (MenuReplace != null) MenuReplace.Header = LocalizationManager.GetString("Menu_Edit_Replace");

            if (MenuAyudaRoot != null) MenuAyudaRoot.Header = LocalizationManager.GetString("Menu_Help");
            if (MenuAbout != null) MenuAbout.Header = LocalizationManager.GetString("Menu_Help_About");

            // Barra superior (Header)
            if (LblAppTitle != null) LblAppTitle.Text = LocalizationManager.GetString("Header_AppTitle");
            if (LblAvatarTag != null) LblAvatarTag.Text = LocalizationManager.GetString("Header_AvatarTag");
            if (TxtTransitionBadge != null) TxtTransitionBadge.Text = LocalizationManager.GetString("Header_TransitionBadge");
            if (BadgeTransition != null) BadgeTransition.ToolTip = LocalizationManager.GetString("Header_TransitionBadge_Tooltip");
            if (!_isPlaying && LblEmotionName != null) LblEmotionName.Text = LocalizationManager.GetString("Header_Emotion_Neutral");

            if (BtnPlay != null) BtnPlay.ToolTip = LocalizationManager.GetString("Header_BtnPlay_Tooltip");
            if (BtnPause != null) BtnPause.ToolTip = LocalizationManager.GetString("Header_BtnPause_Tooltip");
            if (BtnStop != null) BtnStop.ToolTip = LocalizationManager.GetString("Header_BtnStop_Tooltip");

            // Panel Izquierdo: Selectores
            if (LblLanguageTitle != null)
            {
                LblLanguageTitle.Text = (ChkExternalModel?.IsChecked == true)
                    ? LocalizationManager.GetString("Panel_ModelSelectorTitle")
                    : LocalizationManager.GetString("Panel_LanguageTitle");
            }
            if (ChkExternalModel != null) ChkExternalModel.Content = LocalizationManager.GetString("Panel_ExternalModel");
            if (LblVoiceTitle != null) LblVoiceTitle.Text = LocalizationManager.GetString("Panel_VoiceTitle");

            // Panel Piper
            if (LblPiperTitle != null) LblPiperTitle.Text = LocalizationManager.GetString("Piper_PanelTitle");
            if (LblPiperOnnxTitle != null) LblPiperOnnxTitle.Text = LocalizationManager.GetString("Piper_OnnxTitle");
            if (LblPiperJsonTitle != null) LblPiperJsonTitle.Text = LocalizationManager.GetString("Piper_JsonTitle");
            if (BtnBrowseOnnx != null) BtnBrowseOnnx.Content = LocalizationManager.GetString("Piper_Browse");
            if (BtnBrowseJson != null) BtnBrowseJson.Content = LocalizationManager.GetString("Piper_Browse");
            if (string.IsNullOrEmpty(_piperOnnxPath) && LblOnnxPath != null)
                LblOnnxPath.Text = LocalizationManager.GetString("Piper_NoFile");
            if (string.IsNullOrEmpty(_piperJsonPath) && LblJsonPath != null)
                LblJsonPath.Text = LocalizationManager.GetString("Piper_NoFile");

            // Panel VoiceStudio
            if (LblVoiceStudioTitle != null) LblVoiceStudioTitle.Text = LocalizationManager.GetString("VoiceStudio_PanelTitle");
            if (LblVoiceStudioUrlTitle != null) LblVoiceStudioUrlTitle.Text = LocalizationManager.GetString("VoiceStudio_UrlTitle");
            if (BtnConnectVoiceStudio != null) BtnConnectVoiceStudio.Content = LocalizationManager.GetString("VoiceStudio_Connect");
            if (LblVoiceStudioProfileTitle != null) LblVoiceStudioProfileTitle.Text = LocalizationManager.GetString("VoiceStudio_ProfileTitle");
            if (LblVoiceStudioStatus != null && !_voiceManager.HasVoiceStudioConfig)
                LblVoiceStudioStatus.Text = LocalizationManager.GetString("VoiceStudio_Status_Disconnected");

            if (ExpanderVoiceStudio != null) ExpanderVoiceStudio.Header = LocalizationManager.GetString("VoiceStudio_Settings_Expander");
            if (LblGuidanceScaleTitle != null) LblGuidanceScaleTitle.Text = LocalizationManager.GetString("VoiceStudio_GuidanceScale");
            if (LblTShiftTitle != null) LblTShiftTitle.Text = LocalizationManager.GetString("VoiceStudio_TShift");
            if (LblPosTempTitle != null) LblPosTempTitle.Text = LocalizationManager.GetString("VoiceStudio_PosTemp");
            if (LblClassTempTitle != null) LblClassTempTitle.Text = LocalizationManager.GetString("VoiceStudio_ClassTemp");
            if (LblLayerPenaltyTitle != null) LblLayerPenaltyTitle.Text = LocalizationManager.GetString("VoiceStudio_LayerPenalty");
            if (LblNumStepTitle != null) LblNumStepTitle.Text = LocalizationManager.GetString("VoiceStudio_NumStep");
            if (ChkBalanceVolume != null) ChkBalanceVolume.Content = LocalizationManager.GetString("VoiceStudio_BalanceVolume");
            if (ChkDenoise != null) ChkDenoise.Content = LocalizationManager.GetString("VoiceStudio_Denoise");
            if (ChkPostprocess != null) ChkPostprocess.Content = LocalizationManager.GetString("VoiceStudio_Postprocess");

            // Sliders de voz
            if (LblSpeedTitle != null) LblSpeedTitle.Text = LocalizationManager.GetString("Slider_SpeedTitle");
            if (LblPitchTitle != null) LblPitchTitle.Text = LocalizationManager.GetString("Slider_PitchTitle");
            if (LblVolumeTitle != null) LblVolumeTitle.Text = LocalizationManager.GetString("Slider_VolumeTitle");

            // Análisis de emociones
            if (LblEmotionTitle != null) LblEmotionTitle.Text = LocalizationManager.GetString("Emotion_PanelTitle");
            if (ChkUseDefaultEmotionModel != null) ChkUseDefaultEmotionModel.Content = LocalizationManager.GetString("Emotion_UseDefaultModel");
            if (LblCustomEmotionJsonTitle != null) LblCustomEmotionJsonTitle.Text = LocalizationManager.GetString("Emotion_CustomJsonTitle");
            if (BtnLoadEmotionModel != null) BtnLoadEmotionModel.Content = LocalizationManager.GetString("Emotion_Load");
            if (TxtEmotionModelPath != null && TxtEmotionModelPath.Text == "Ningún archivo seleccionado")
                TxtEmotionModelPath.Text = LocalizationManager.GetString("Emotion_NoFile");

            // Botones inferiores y tooltips
            if (BtnResetSettings != null) BtnResetSettings.ToolTip = LocalizationManager.GetString("Btn_Reset_Tooltip");
            if (BtnDownloadAudio != null) BtnDownloadAudio.ToolTip = LocalizationManager.GetString("Btn_DownloadAudio_Tooltip");
            if (BtnSegmentedDownload != null) BtnSegmentedDownload.ToolTip = LocalizationManager.GetString("Btn_SegmentedDownload_Tooltip");

            // Botones inferiores del editor de texto (solo tooltips, conservando iconos)
            if (BtnToggleAutoScroll != null)
            {
                BtnToggleAutoScroll.ToolTip = LocalizationManager.GetString("Editor_BtnAutoScroll_Tooltip");
            }
            if (BtnLocateSegment != null)
            {
                BtnLocateSegment.ToolTip = LocalizationManager.GetString("Editor_BtnLocateSegment_Tooltip");
            }
            if (BtnClearMemory != null)
            {
                BtnClearMemory.ToolTip = LocalizationManager.GetString("Editor_BtnClearMemory_Tooltip");
            }
            if (BtnClearText != null)
            {
                BtnClearText.ToolTip = LocalizationManager.GetString("Editor_BtnClearText_Tooltip");
            }
            if (LblEditorPlaceholder != null)
            {
                LblEditorPlaceholder.Text = LocalizationManager.GetString("Editor_Placeholder");
            }

            UpdateCharCount();

            // Actualizar ventana de búsqueda y reemplazo si está abierta
            _findReplaceWindow?.ApplyLanguage();
        }

        /// <summary>
        /// Sincroniza las marcas de verificación del menú de idiomas según el idioma de UI activo.
        /// </summary>
        private void UpdateLanguageMenuCheckmarks()
        {
            if (MenuLangEs == null || MenuLangEn == null || MenuLangZh == null) return;

            string cur = LocalizationManager.CurrentLanguage;
            MenuLangEs.IsChecked = (cur == "es");
            MenuLangEn.IsChecked = (cur == "en");
            MenuLangZh.IsChecked = (cur == "zh");
            if (MenuLangRu != null) MenuLangRu.IsChecked = (cur == "ru");
        }

        #endregion

        #region Menú Edición (Búsqueda y Reemplazo estilo Notepad)

        private void OpenFindReplaceDialog(bool isReplaceMode)
        {
            if (_findReplaceWindow == null)
            {
                _findReplaceWindow = new FindReplaceWindow(this, isReplaceMode);
            }
            else
            {
                _findReplaceWindow.ApplyLanguage();
                _findReplaceWindow.SetMode(isReplaceMode);
            }

            // Si hay texto seleccionado en una sola línea en el editor, colocarlo como término de búsqueda inicial
            string selectedText = RtbInput.Selection.Text?.Trim() ?? "";
            if (!string.IsNullOrEmpty(selectedText) && !selectedText.Contains('\n') && !selectedText.Contains('\r'))
            {
                _findReplaceWindow.SearchText = selectedText;
            }

            _findReplaceWindow.Show();
            _findReplaceWindow.Activate();
        }

        private void MenuFind_Click(object sender, RoutedEventArgs e)
        {
            OpenFindReplaceDialog(isReplaceMode: false);
        }

        private void MenuReplace_Click(object sender, RoutedEventArgs e)
        {
            OpenFindReplaceDialog(isReplaceMode: true);
        }

        private void MenuFindNext_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_lastSearchQuery))
            {
                OpenFindReplaceDialog(isReplaceMode: false);
                return;
            }

            FindTextInEditor(_lastSearchQuery, _lastMatchCase, _lastWholeWord, searchDown: true);
        }

        private void MenuFindPrev_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_lastSearchQuery))
            {
                OpenFindReplaceDialog(isReplaceMode: false);
                return;
            }

            FindTextInEditor(_lastSearchQuery, _lastMatchCase, _lastWholeWord, searchDown: false);
        }

        /// <summary>
        /// Busca la siguiente o anterior aparición del texto en el RichTextBox respetando mayúsculas/minúsculas y palabra completa.
        /// </summary>
        public bool FindTextInEditor(string query, bool matchCase, bool wholeWord, bool searchDown, bool wrapAround = true)
        {
            if (string.IsNullOrEmpty(query)) return false;

            _lastSearchQuery = query;
            _lastMatchCase = matchCase;
            _lastWholeWord = wholeWord;

            var (fullText, pointers) = ExtractTextAndPointers();
            if (string.IsNullOrEmpty(fullText) || pointers.Count == 0) return false;

            // Determinar la posición de carácter del cursor dentro del texto
            TextPointer currentPt = searchDown ? RtbInput.Selection.End : RtbInput.Selection.Start;
            int currentOffset = 0;
            for (int i = 0; i < pointers.Count; i++)
            {
                if (pointers[i].CompareTo(currentPt) >= 0)
                {
                    currentOffset = i;
                    break;
                }
                if (i == pointers.Count - 1)
                {
                    currentOffset = pointers.Count;
                }
            }

            StringComparison comp = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            int matchIndex = -1;

            if (searchDown)
            {
                matchIndex = FindNextMatchIndex(fullText, query, currentOffset, comp, wholeWord);
                if (matchIndex < 0 && wrapAround)
                {
                    matchIndex = FindNextMatchIndex(fullText, query, 0, comp, wholeWord);
                }
            }
            else
            {
                matchIndex = FindPrevMatchIndex(fullText, query, currentOffset - 1, comp, wholeWord);
                if (matchIndex < 0 && wrapAround)
                {
                    matchIndex = FindPrevMatchIndex(fullText, query, fullText.Length - 1, comp, wholeWord);
                }
            }

            if (matchIndex >= 0 && matchIndex < pointers.Count)
            {
                TextPointer start = pointers[matchIndex];
                int endCharIdx = matchIndex + query.Length;
                TextPointer end = (endCharIdx < pointers.Count)
                    ? pointers[endCharIdx]
                    : (pointers[pointers.Count - 1].GetPositionAtOffset(1, LogicalDirection.Forward) ?? RtbInput.Document.ContentEnd);

                RtbInput.Selection.Select(start, end);
                RtbInput.Focus();
                return true;
            }

            return false;
        }

        /// <summary>
        /// Reemplaza la selección actual si coincide con la búsqueda y busca la siguiente aparición.
        /// </summary>
        public bool ReplaceTextInEditor(string query, string replaceWith, bool matchCase, bool wholeWord)
        {
            if (string.IsNullOrEmpty(query)) return false;

            string selectedText = RtbInput.Selection.Text;
            bool isMatch = string.Equals(selectedText, query, matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);

            if (isMatch && (!wholeWord || IsCurrentSelectionWholeWord()))
            {
                RtbInput.Selection.Text = replaceWith;
                FindTextInEditor(query, matchCase, wholeWord, searchDown: true);
                return true;
            }

            return FindTextInEditor(query, matchCase, wholeWord, searchDown: true);
        }

        /// <summary>
        /// Reemplaza todas las apariciones del texto en el RichTextBox desde el inicio hasta el final.
        /// </summary>
        public int ReplaceAllTextInEditor(string query, string replaceWith, bool matchCase, bool wholeWord)
        {
            if (string.IsNullOrEmpty(query)) return 0;

            RtbInput.Selection.Select(RtbInput.Document.ContentStart, RtbInput.Document.ContentStart);

            int count = 0;
            while (FindTextInEditor(query, matchCase, wholeWord, searchDown: true, wrapAround: false))
            {
                RtbInput.Selection.Text = replaceWith;
                RtbInput.Selection.Select(RtbInput.Selection.End, RtbInput.Selection.End);
                count++;
            }

            return count;
        }

        private bool IsCurrentSelectionWholeWord()
        {
            var (fullText, pointers) = ExtractTextAndPointers();
            int startIdx = -1;
            for (int i = 0; i < pointers.Count; i++)
            {
                if (pointers[i].CompareTo(RtbInput.Selection.Start) >= 0)
                {
                    startIdx = i;
                    break;
                }
            }

            if (startIdx >= 0)
            {
                return IsWholeWordMatch(fullText, startIdx, RtbInput.Selection.Text.Length);
            }
            return true;
        }

        private static int FindNextMatchIndex(string fullText, string query, int startIndex, StringComparison comp, bool wholeWord)
        {
            if (startIndex < 0 || startIndex >= fullText.Length) return -1;

            int idx = startIndex;
            while (idx <= fullText.Length - query.Length)
            {
                int found = fullText.IndexOf(query, idx, comp);
                if (found < 0) return -1;

                if (!wholeWord || IsWholeWordMatch(fullText, found, query.Length))
                {
                    return found;
                }
                idx = found + 1;
            }
            return -1;
        }

        private static int FindPrevMatchIndex(string fullText, string query, int startIndex, StringComparison comp, bool wholeWord)
        {
            if (startIndex < 0) return -1;
            if (startIndex > fullText.Length - query.Length)
                startIndex = fullText.Length - query.Length;

            int idx = startIndex;
            while (idx >= 0)
            {
                int found = fullText.LastIndexOf(query, idx, comp);
                if (found < 0) return -1;

                if (!wholeWord || IsWholeWordMatch(fullText, found, query.Length))
                {
                    return found;
                }
                idx = found - 1;
            }
            return -1;
        }

        private static bool IsWholeWordMatch(string text, int index, int length)
        {
            if (index > 0 && char.IsLetterOrDigit(text[index - 1]))
                return false;

            int afterIndex = index + length;
            if (afterIndex < text.Length && char.IsLetterOrDigit(text[afterIndex]))
                return false;

            return true;
        }

        /// <summary>
        /// Recorre el FlowDocument del RichTextBox y extrae una cadena de texto plana continua
        /// junto con un mapa exacto de cada carácter a su correspondiente TextPointer dentro del documento.
        /// </summary>
        private (string FullText, List<TextPointer> Pointers) ExtractTextAndPointers()
        {
            var sb = new System.Text.StringBuilder();
            var pointers = new List<TextPointer>();

            TextPointer nav = RtbInput.Document.ContentStart;
            while (nav != null && nav.CompareTo(RtbInput.Document.ContentEnd) < 0)
            {
                TextPointerContext context = nav.GetPointerContext(LogicalDirection.Forward);
                if (context == TextPointerContext.Text)
                {
                    string text = nav.GetTextInRun(LogicalDirection.Forward);
                    for (int i = 0; i < text.Length; i++)
                    {
                        TextPointer? pt = nav.GetPositionAtOffset(i, LogicalDirection.Forward);
                        if (pt != null)
                        {
                            sb.Append(text[i]);
                            pointers.Add(pt);
                        }
                    }
                }
                else if (context == TextPointerContext.ElementStart)
                {
                    var elem = nav.GetAdjacentElement(LogicalDirection.Forward);
                    if (elem is LineBreak)
                    {
                        sb.Append('\n');
                        pointers.Add(nav);
                    }
                    else if (elem is Paragraph && sb.Length > 0 && sb[sb.Length - 1] != '\n')
                    {
                        sb.Append('\n');
                        pointers.Add(nav);
                    }
                }
                nav = nav.GetNextContextPosition(LogicalDirection.Forward);
            }

            return (sb.ToString(), pointers);
        }

        #endregion

        #region Menú Ayuda (Créditos y Acerca de)

        private void MenuAbout_Click(object sender, RoutedEventArgs e)
        {
            var aboutWin = new AboutWindow
            {
                Owner = this
            };
            aboutWin.ShowDialog();
        }

        #endregion

        protected override void OnClosed(EventArgs e)
        {
            try
            {
                _playbackCts?.Cancel();
                _playbackCts?.Dispose();
                _findReplaceWindow?.Close();
            }
            catch { }

            CleanupTempSegmentFiles();
            _voiceManager.Dispose();
            base.OnClosed(e);
        }
    }
}
