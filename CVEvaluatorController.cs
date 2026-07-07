using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;
using System.Text;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Xobject;
using Microsoft.AspNetCore.Authorization;

namespace DucaCheckPro.Controllers
{
    [Authorize(Roles = "RRHH,Administrador")]
    [Route("api/[controller]")]
    [ApiController]
    public class CVEvaluatorController : ControllerBase
    {
        private readonly IConfiguration _configuration;
        private readonly HttpClient _httpClient;

        public CVEvaluatorController(IConfiguration configuration, IHttpClientFactory httpClientFactory)
        {
            _configuration = configuration;
            _httpClient = httpClientFactory.CreateClient();
        }

        [HttpPost("evaluar")]
        public async Task<IActionResult> Evaluar([FromForm] FormularioEvaluacion form)
        {
            string apiKey = _configuration["Anthropic:ApiKey"] ?? "";
            if (string.IsNullOrEmpty(apiKey))
                return StatusCode(500, new { Mensaje = "API Key de Anthropic no configurada." });

            if (form.Archivos == null || !form.Archivos.Any())
                return BadRequest(new { Mensaje = "No se subieron archivos." });

            var resultadosFinales = new List<object>();

            _httpClient.DefaultRequestHeaders.Clear();
            _httpClient.DefaultRequestHeaders.Add("x-api-key", apiKey);
            _httpClient.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");

            foreach (var archivo in form.Archivos)
            {
                try
                {
                    string textoCV = "";
                    string fotoBase64 = null;

                    using (var memoryStream = new MemoryStream())
                    {
                        await archivo.CopyToAsync(memoryStream);
                        memoryStream.Position = 0;

                        using var pdfReader = new PdfReader(memoryStream);
                        using var pdfDocument = new PdfDocument(pdfReader);

                        // Recorremos las páginas del PDF
                        for (int i = 1; i <= pdfDocument.GetNumberOfPages(); i++)
                        {
                            var page = pdfDocument.GetPage(i);

                            // 1. Extraer el texto para la IA
                            textoCV += PdfTextExtractor.GetTextFromPage(page) + "\n";

                            // 2. Extraer la imagen (Solo la primera que cumpla el criterio de peso)
                            if (fotoBase64 == null)
                            {
                                var dict = page.GetPdfObject();
                                var resources = dict.GetAsDictionary(PdfName.Resources);
                                if (resources != null)
                                {
                                    var xobjects = resources.GetAsDictionary(PdfName.XObject);
                                    if (xobjects != null)
                                    {
                                        foreach (var key in xobjects.KeySet())
                                        {
                                            var stream = xobjects.GetAsStream(key);
                                            if (stream != null && PdfName.Image.Equals(stream.GetAsName(PdfName.Subtype)))
                                            {
                                                try
                                                {
                                                    var pdfImage = new PdfImageXObject((PdfStream)stream);
                                                    byte[] imageBytes = pdfImage.GetImageBytes();

                                                    // Filtro de tamaño: Evita íconos pequeños de redes sociales (5KB)
                                                    if (imageBytes != null && imageBytes.Length > 5120)
                                                    {
                                                        fotoBase64 = Convert.ToBase64String(imageBytes);
                                                        break;
                                                    }
                                                }
                                                catch { /* Ignorar imágenes corruptas o no soportadas */ }
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }

                    // PROMPT CONFIGURADO PARA MATCHEAR EL DISEÑO EXACTO
                    var prompt = $@"
Eres un reclutador experto de alto nivel en Recursos Humanos. Evalúa el siguiente currículum para el puesto de: '{form.Puesto}'.
Instrucciones extra del reclutador: {form.InstruccionesExtra}

Reglas estrictas para tu evaluación:
1. Analiza si el candidato cumple la experiencia y requisitos básicos.
2. Identifica 'Banderas a revisar' (brechas laborales, falta de certificaciones, datos omitidos como tipos de licencia, etc.).
3. FUNDAMENTAL: Las 'preguntasSugeridas' deben formularse DEPENDIENDO DIRECTAMENTE de las 'banderasARevisar' detectadas. Sirven para que el entrevistador aclare esas dudas específicas.
4. Crea un resumen profesional del perfil de máximo 3 líneas.

Curriculum: {textoCV}

Tu respuesta debe ser ÚNICAMENTE un objeto JSON válido, sin formato markdown ni explicaciones adicionales exteriores al objeto:
{{
  ""pasaEliminatorios"": true o false,
  ""motivoEliminatorio"": ""Explicación general de la decisión"",
  ""resumenPerfil"": ""Párrafo corto resumiendo la trayectoria y ajuste del candidato"",
  ""detalleRequisitos"": ""Explicación de los años de experiencia encontrados vs los requeridos"",
  ""puntuacionTotal"": numero de 0 al 100,
  ""habilidadesEncontradas"": [""habilidad 1"", ""habilidad 2""],
  ""detalleCompetencias"": [ 
    {{ 
      ""competencia"": ""Experiencia relevante al puesto"", 
      ""puntajeObtenido"": numero, 
      ""justificacion"": ""texto descriptivo"" 
    }},
    {{ 
      ""competencia"": ""Formación y certificaciones"", 
      ""puntajeObtenido"": numero, 
      ""justificacion"": ""texto descriptivo"" 
    }},
    {{ 
      ""competencia"": ""Habilidades técnicas requeridas"", 
      ""puntajeObtenido"": numero, 
      ""justificacion"": ""texto descriptivo"" 
    }},
    {{ 
      ""competencia"": ""Idiomas y comunicación"", 
      ""puntajeObtenido"": numero, 
      ""justificacion"": ""texto descriptivo"" 
    }}
  ],
  ""fortalezas"": [""fortaleza 1"", ""fortaleza 2""],
  ""banderasARevisar"": [""alerta 1"", ""alerta 2""],
  ""preguntasSugeridas"": [""pregunta específica para alerta 1"", ""pregunta específica para alerta 2""]
}}";

                    var requestBody = new { model = "claude-opus-4-8", max_tokens = 2500, messages = new[] { new { role = "user", content = prompt } } };
                    var content = new StringContent(JsonSerializer.Serialize(requestBody), Encoding.UTF8, "application/json");
                    var response = await _httpClient.PostAsync("https://api.anthropic.com/v1/messages", content);

                    if (!response.IsSuccessStatusCode) { continue; }

                    var responseString = await response.Content.ReadAsStringAsync();
                    using var jsonDoc = JsonDocument.Parse(responseString);
                    var respuestaIA = jsonDoc.RootElement.GetProperty("content")[0].GetProperty("text").GetString();

                    // Limpieza de formato markdown
                    respuestaIA = respuestaIA.Replace("```json", "").Replace("```", "").Trim();
                    int startIndex = respuestaIA.IndexOf('{');
                    int endIndex = respuestaIA.LastIndexOf('}');
                    if (startIndex >= 0 && endIndex >= startIndex) { respuestaIA = respuestaIA.Substring(startIndex, endIndex - startIndex + 1); }

                    var opcionesJson = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    var evaluacion = JsonSerializer.Deserialize<EvaluacionIA>(respuestaIA, opcionesJson);

                    // Añadir el resultado estructurado
                    resultadosFinales.Add(new
                    {
                        Estado = "Éxito",
                        Archivo = archivo.FileName,
                        Evaluacion = evaluacion,
                        FotoBase64 = fotoBase64
                    });
                }
                catch (Exception ex)
                {
                    resultadosFinales.Add(new { Estado = "Error", Archivo = archivo.FileName, Detalle = ex.Message });
                }
            }

            return Ok(new { Mensaje = "Evaluación completada", TotalProcesados = form.Archivos.Count, Resultados = resultadosFinales });
        }
    }

    // MODELOS DE DATOS 
    public class FormularioEvaluacion
    {
        public string Puesto { get; set; }
        public string? InstruccionesExtra { get; set; }
        public List<IFormFile> Archivos { get; set; }
    }

    public class EvaluacionIA
    {
        public bool PasaEliminatorios { get; set; }
        public string? MotivoEliminatorio { get; set; }
        public int PuntuacionTotal { get; set; }

        // Propiedades añadidas para la cabecera y requisitos
        public string? ResumenPerfil { get; set; }
        public string? DetalleRequisitos { get; set; }

        public List<string>? HabilidadesEncontradas { get; set; }
        public List<CompetenciaEvaluada>? DetalleCompetencias { get; set; }
        public List<string>? Fortalezas { get; set; }
        public List<string>? BanderasARevisar { get; set; }
        public List<string>? PreguntasSugeridas { get; set; }
    }

    public class CompetenciaEvaluada
    {
        public string Competencia { get; set; }
        public int PuntajeObtenido { get; set; }
        public string Justificacion { get; set; }
    }
}