using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Autodesk.Navisworks.Api;
using Autodesk.Navisworks.Api.Clash;
using Autodesk.Navisworks.Api.Plugins;
using NWApplication = Autodesk.Navisworks.Api.Application;

namespace Copilot.NavisworksMcp
{
    [Plugin("CopilotNavisworksMcpBridge", "FLORIN", DisplayName = "Copilot Navisworks MCP Bridge")]
    public sealed class BridgePlugin : EventWatcherPlugin
    {
        public override void OnLoaded()
        {
            BridgeServer.Start();
        }

        public override void OnUnloading()
        {
            BridgeServer.Stop();
        }
    }

    [Plugin("CopilotNavisworksMcpCommand", "FLORIN", DisplayName = "Copilot Navisworks MCP")]
    [AddInPlugin(AddInLocation.AddIn)]
    public sealed class BridgeStatusCommand : AddInPlugin
    {
        public override int Execute(params string[] parameters)
        {
            BridgeServer.Start();
            MessageBox.Show(
                "The Navisworks MCP bridge is running.\r\n\r\n" +
                "Use the navisworks_* tools in VS Code Copilot Chat. Keep Navisworks open, " +
                "and open a model before using model-specific tools.",
                "Copilot Navisworks MCP",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return 0;
        }
    }

    internal static class BridgeServer
    {
        private const int MaxRequestBytes = 1048576;
        private const int MaxItems = 100000;
        private static readonly object Sync = new object();
        private static TcpListener _listener;
        private static Thread _listenerThread;
        private static Control _uiControl;
        private static bool _running;
        private static string _token;
        private static string _statePath;
        private static string _logPath;
        private static int _port;

        public static void Start()
        {
            lock (Sync)
            {
                if (_running)
                    return;

                string directory = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "NavisworksMcp");
                Directory.CreateDirectory(directory);
                _statePath = Path.Combine(directory, "bridge.json");
                _logPath = Path.Combine(directory, "bridge.log");
                _token = CreateToken();

                _uiControl = new Control();
                IntPtr handle = _uiControl.Handle;
                _listener = new TcpListener(IPAddress.Loopback, 0);
                _listener.Start();
                _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
                _running = true;
                WriteState();

                _listenerThread = new Thread(Listen);
                _listenerThread.IsBackground = true;
                _listenerThread.Name = "Navisworks MCP bridge";
                _listenerThread.Start();
                Log("Bridge started on loopback port " + _port.ToString());
            }
        }

        public static void Stop()
        {
            lock (Sync)
            {
                if (!_running)
                    return;

                _running = false;
                try
                {
                    _listener.Stop();
                }
                catch (SocketException ex)
                {
                    Log("Listener shutdown: " + ex.Message);
                }
                _listener = null;

                try
                {
                    if (_uiControl != null)
                        _uiControl.Dispose();
                }
                catch (InvalidOperationException ex)
                {
                    Log("UI dispatcher shutdown: " + ex.Message);
                }
                _uiControl = null;

                RemoveStateIfOwned();
                Log("Bridge stopped");
            }
        }

        private static string CreateToken()
        {
            byte[] bytes = new byte[32];
            using (RandomNumberGenerator generator = RandomNumberGenerator.Create())
                generator.GetBytes(bytes);
            return Convert.ToBase64String(bytes);
        }

        private static void WriteState()
        {
            var state = new Dictionary<string, object>();
            state["port"] = _port;
            state["token"] = _token;
            state["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id;
            string json = new JavaScriptSerializer().Serialize(state);
            File.WriteAllText(_statePath, json, new UTF8Encoding(false));
        }

        private static void RemoveStateIfOwned()
        {
            if (!File.Exists(_statePath))
                return;

            try
            {
                var serializer = new JavaScriptSerializer();
                var state = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(_statePath));
                object pidValue;
                if (state.TryGetValue("pid", out pidValue) &&
                    Convert.ToInt32(pidValue) == System.Diagnostics.Process.GetCurrentProcess().Id)
                    File.Delete(_statePath);
            }
            catch (IOException ex)
            {
                Log("Could not remove bridge state: " + ex.Message);
            }
            catch (ArgumentException ex)
            {
                Log("Could not parse bridge state during shutdown: " + ex.Message);
            }
        }

        private static void Log(string message)
        {
            if (String.IsNullOrEmpty(_logPath))
                return;
            try
            {
                File.AppendAllText(
                    _logPath,
                    DateTime.UtcNow.ToString("o") + " " + message + Environment.NewLine,
                    new UTF8Encoding(false));
            }
            catch (IOException)
            {
                // Logging must not stop Navisworks shutdown or the bridge listener.
            }
        }

        private static void Listen()
        {
            TcpListener listener = _listener;
            while (_running)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate(object state)
                    {
                        HandleClient((TcpClient)state);
                    }, client);
                }
                catch (SocketException ex)
                {
                    if (_running)
                        Log("Listener error: " + ex.Message);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private static void HandleClient(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 15000;
                    client.SendTimeout = 15000;
                    NetworkStream stream = client.GetStream();
                    HttpRequest request = ReadRequest(stream);
                    if (request.Path == "/health" && request.Method == "GET")
                    {
                        WriteResponse(stream, 200, new Dictionary<string, object>
                        {
                            { "ok", true }
                        });
                        return;
                    }

                    string authorization;
                    if (!request.Headers.TryGetValue("authorization", out authorization) ||
                        !String.Equals(authorization, "Bearer " + _token, StringComparison.Ordinal))
                    {
                        WriteResponse(stream, 401, Error("Unauthorized"));
                        return;
                    }

                    if (request.Method != "POST" || request.Path != "/api")
                    {
                        WriteResponse(stream, 404, Error("Unknown bridge endpoint"));
                        return;
                    }

                    var serializer = new JavaScriptSerializer();
                    var payload = serializer.Deserialize<Dictionary<string, object>>(request.Body);
                    string command = GetString(payload, "command", true);
                    object input;
                    payload.TryGetValue("input", out input);
                    object result = InvokeOnUiThread(command, input);
                    WriteResponse(stream, 200, new Dictionary<string, object>
                    {
                        { "ok", true },
                        { "data", result }
                    });
                }
                catch (Exception ex)
                {
                    Log("Request failed: " + ex);
                    try
                    {
                        WriteResponse(client.GetStream(), 500, Error(ex.Message));
                    }
                    catch (IOException writeError)
                    {
                        Log("Could not return request error: " + writeError.Message);
                    }
                }
            }
        }

        private static HttpRequest ReadRequest(NetworkStream stream)
        {
            var headerBytes = new List<byte>();
            int previous1 = -1;
            int previous2 = -1;
            int previous3 = -1;
            while (headerBytes.Count < 8192)
            {
                int next = stream.ReadByte();
                if (next < 0)
                    throw new EndOfStreamException("Client closed before sending HTTP headers.");
                headerBytes.Add((byte)next);
                if (previous3 == 13 && previous2 == 10 && previous1 == 13 && next == 10)
                    break;
                previous3 = previous2;
                previous2 = previous1;
                previous1 = next;
            }

            if (headerBytes.Count >= 8192)
                throw new InvalidDataException("HTTP headers exceed the size limit.");

            string headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            string[] lines = headerText.Split(new string[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0)
                throw new InvalidDataException("Missing HTTP request line.");
            string[] requestParts = lines[0].Split(' ');
            if (requestParts.Length < 2)
                throw new InvalidDataException("Invalid HTTP request line.");

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int separator = lines[i].IndexOf(':');
                if (separator <= 0)
                    continue;
                headers[lines[i].Substring(0, separator).Trim()] =
                    lines[i].Substring(separator + 1).Trim();
            }

            string lengthText;
            int bodyLength = 0;
            if (headers.TryGetValue("content-length", out lengthText) &&
                !Int32.TryParse(lengthText, out bodyLength))
                throw new InvalidDataException("Invalid Content-Length.");
            if (bodyLength < 0 || bodyLength > MaxRequestBytes)
                throw new InvalidDataException("Request body exceeds the size limit.");

            byte[] body = new byte[bodyLength];
            int offset = 0;
            while (offset < body.Length)
            {
                int read = stream.Read(body, offset, body.Length - offset);
                if (read <= 0)
                    throw new EndOfStreamException("Client closed before sending the full request.");
                offset += read;
            }

            return new HttpRequest
            {
                Method = requestParts[0],
                Path = requestParts[1],
                Headers = headers,
                Body = Encoding.UTF8.GetString(body)
            };
        }

        private static void WriteResponse(NetworkStream stream, int status, object payload)
        {
            string body = new JavaScriptSerializer().Serialize(payload);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body);
            string statusText = status == 200 ? "OK" : (status == 401 ? "Unauthorized" : "Error");
            string headers = "HTTP/1.1 " + status.ToString() + " " + statusText + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length.ToString() + "\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Write(bodyBytes, 0, bodyBytes.Length);
            stream.Flush();
        }

        private static Dictionary<string, object> Error(string message)
        {
            return new Dictionary<string, object> { { "ok", false }, { "error", message } };
        }

        private static object InvokeOnUiThread(string command, object input)
        {
            if (_uiControl == null || _uiControl.IsDisposed)
                throw new InvalidOperationException("Navisworks UI dispatcher is not available.");

            object result = null;
            Exception failure = null;
            using (var completed = new ManualResetEvent(false))
            {
                _uiControl.BeginInvoke((MethodInvoker)delegate
                {
                    try
                    {
                        result = Dispatch(command, input);
                    }
                    catch (Exception ex)
                    {
                        failure = ex;
                    }
                    finally
                    {
                        completed.Set();
                    }
                });

                if (!completed.WaitOne(TimeSpan.FromSeconds(60)))
                    throw new TimeoutException("Navisworks did not complete the request within 60 seconds.");
            }

            if (failure != null)
                throw new InvalidOperationException(failure.Message, failure);
            return result;
        }

        private static object Dispatch(string command, object rawInput)
        {
            Dictionary<string, object> input = rawInput as Dictionary<string, object>;
            if (input == null)
                input = new Dictionary<string, object>();

            switch (command)
            {
                case "context": return GetContext();
                case "search_items": return SearchItems(input);
                case "item_properties": return GetItemProperties(input);
                case "quantities": return SummarizeQuantities(input);
                case "get_selection": return GetSelection();
                case "set_selection": return SetSelection(input);
                case "set_visibility": return SetVisibility(input);
                case "unhide_all": return UnhideAll();
                case "list_viewpoints": return ListViewpoints();
                case "create_viewpoint": return CreateViewpoint(input);
                case "activate_viewpoint": return ActivateViewpoint(input);
                case "rename_viewpoint": return RenameViewpoint(input);
                case "list_selection_sets": return ListSelectionSets();
                case "create_selection_set": return CreateSelectionSet(input);
                case "apply_selection_set": return ApplySelectionSet(input);
                case "delete_selection_set": return DeleteSelectionSet(input);
                case "list_clash_tests": return ListClashTests();
                case "get_clash_results": return GetClashResults(input);
                case "create_clash_test": return CreateClashTest(input);
                case "update_clash_test": return UpdateClashTest(input);
                case "run_clash_test": return RunClashTest(input);
                case "update_clash_result": return UpdateClashResult(input);
                default: throw new ArgumentException("Unsupported Navisworks command: " + command);
            }
        }

        private static Document GetDocument(bool required)
        {
            Document document = NWApplication.ActiveDocument;
            if (document == null)
                document = NWApplication.MainDocument;
            if (required && document == null)
                throw new InvalidOperationException("No Navisworks document is open. Open a model in Navisworks Manage 2025.");
            return document;
        }

        private static object GetContext()
        {
            Document document = GetDocument(false);
            var result = new Dictionary<string, object>();
            result["connected"] = true;
            result["documentLoaded"] = document != null;
            result["processId"] = System.Diagnostics.Process.GetCurrentProcess().Id;
            if (document == null)
                return result;

            result["fileName"] = document.CurrentFileName ?? String.Empty;
            result["rootModelCount"] = document.Models.CreateCollectionFromRootItems().Count;
            result["itemCount"] = CollectItems(document, MaxItems).Count;
            result["selectionCount"] = document.CurrentSelection.SelectedItems.Count;
            result["viewpointCount"] = FlattenSavedItems(document.SavedViewpoints.Value).Count;
            result["selectionSetCount"] = FlattenSavedItems(document.SelectionSets.Value).Count;
            result["clashTestCount"] = GetClashTests(document).Count;
            return result;
        }

        private static List<ModelItem> CollectItems(Document document, int limit)
        {
            var items = new List<ModelItem>();
            foreach (ModelItem root in document.Models.CreateCollectionFromRootItems())
            {
                foreach (ModelItem item in root.DescendantsAndSelf)
                {
                    items.Add(item);
                    if (items.Count >= limit)
                        return items;
                }
            }
            return items;
        }

        private static Dictionary<Guid, ModelItem> BuildItemIndex(Document document)
        {
            var index = new Dictionary<Guid, ModelItem>();
            foreach (ModelItem item in CollectItems(document, MaxItems))
            {
                if (item.InstanceGuid != Guid.Empty && !index.ContainsKey(item.InstanceGuid))
                    index.Add(item.InstanceGuid, item);
            }
            return index;
        }

        private static List<ModelItem> ResolveItems(Document document, object values)
        {
            List<string> ids = GetStringList(values, "itemGuids");
            if (ids.Count == 0)
                throw new ArgumentException("Provide at least one item GUID.");

            Dictionary<Guid, ModelItem> index = BuildItemIndex(document);
            var found = new List<ModelItem>();
            var missing = new List<string>();
            foreach (string value in ids)
            {
                Guid guid;
                ModelItem item;
                if (!Guid.TryParse(value, out guid) || !index.TryGetValue(guid, out item))
                    missing.Add(value);
                else
                    found.Add(item);
            }
            if (missing.Count > 0)
                throw new ArgumentException("These item GUIDs were not found in the open model: " + String.Join(", ", missing.ToArray()));
            return found;
        }

        private static object SearchItems(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            string query = GetString(input, "query", true);
            string propertyFilter = GetString(input, "propertyName", false);
            int limit = GetInt(input, "limit", 50);
            if (limit < 1 || limit > 200)
                throw new ArgumentOutOfRangeException("limit", "Limit must be between 1 and 200.");

            var results = new List<object>();
            List<ModelItem> items = CollectItems(document, MaxItems);
            bool truncated = false;
            foreach (ModelItem item in items)
            {
                if (MatchesItem(item, query, propertyFilter))
                {
                    results.Add(DescribeItem(item));
                    if (results.Count >= limit)
                    {
                        truncated = true;
                        break;
                    }
                }
            }
            return new Dictionary<string, object>
            {
                { "matches", results },
                { "count", results.Count },
                { "truncated", truncated },
                { "itemsScanned", items.Count }
            };
        }

        private static bool MatchesItem(ModelItem item, string query, string propertyFilter)
        {
            if (String.IsNullOrEmpty(propertyFilter) &&
                (item.DisplayName ?? String.Empty).IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            foreach (PropertyCategory category in item.PropertyCategories)
            {
                foreach (DataProperty property in category.Properties)
                {
                    if (!String.IsNullOrEmpty(propertyFilter) &&
                        (property.Name ?? String.Empty).IndexOf(propertyFilter, StringComparison.OrdinalIgnoreCase) < 0 &&
                        (property.DisplayName ?? String.Empty).IndexOf(propertyFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    string value = VariantToText(property.Value);
                    if (value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private static object GetItemProperties(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            List<ModelItem> items = ResolveItems(document, input);
            var result = new List<object>();
            foreach (ModelItem item in items)
            {
                var categories = new List<object>();
                int propertyCount = 0;
                foreach (PropertyCategory category in item.PropertyCategories)
                {
                    var properties = new List<object>();
                    foreach (DataProperty property in category.Properties)
                    {
                        properties.Add(new Dictionary<string, object>
                        {
                            { "name", property.Name ?? String.Empty },
                            { "displayName", property.DisplayName ?? String.Empty },
                            { "value", VariantToJson(property.Value) }
                        });
                        propertyCount++;
                        if (propertyCount >= 300)
                            break;
                    }
                    categories.Add(new Dictionary<string, object>
                    {
                        { "name", category.Name ?? String.Empty },
                        { "displayName", category.DisplayName ?? String.Empty },
                        { "properties", properties }
                    });
                    if (propertyCount >= 300 || categories.Count >= 60)
                        break;
                }

                var itemResult = (Dictionary<string, object>)DescribeItem(item);
                itemResult["propertyCategories"] = categories;
                result.Add(itemResult);
            }
            return new Dictionary<string, object> { { "items", result } };
        }

        private static object SummarizeQuantities(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            string propertyName = GetString(input, "propertyName", true);
            string categoryName = GetString(input, "categoryName", false);
            bool selectedOnly = GetBool(input, "selectedOnly", true);
            List<ModelItem> items = selectedOnly
                ? new List<ModelItem>(document.CurrentSelection.SelectedItems)
                : CollectItems(document, MaxItems);

            double total = 0.0;
            int numericCount = 0;
            string unitKind = null;
            var details = new List<object>();
            foreach (ModelItem item in items)
            {
                foreach (PropertyCategory category in item.PropertyCategories)
                {
                    if (!String.IsNullOrEmpty(categoryName) &&
                        !String.Equals(category.Name, categoryName, StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(category.DisplayName, categoryName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    foreach (DataProperty property in category.Properties)
                    {
                        if (!String.Equals(property.Name, propertyName, StringComparison.OrdinalIgnoreCase) &&
                            !String.Equals(property.DisplayName, propertyName, StringComparison.OrdinalIgnoreCase))
                            continue;

                        double numeric;
                        string units;
                        if (!TryGetNumber(property.Value, out numeric, out units))
                            continue;
                        if (unitKind != null && unitKind != units)
                            throw new InvalidOperationException("The selected property has mixed value types; filter to one category or inspect item properties.");
                        unitKind = units;
                        total += numeric;
                        numericCount++;
                        if (details.Count < 100)
                        {
                            var detail = (Dictionary<string, object>)DescribeItem(item);
                            detail["category"] = category.DisplayName;
                            detail["property"] = property.DisplayName;
                            detail["value"] = numeric;
                            detail["unitKind"] = units;
                            details.Add(detail);
                        }
                    }
                }
            }

            if (selectedOnly && items.Count == 0)
                throw new InvalidOperationException("Nothing is selected. Select model items or set selectedOnly=false.");
            return new Dictionary<string, object>
            {
                { "propertyName", propertyName },
                { "categoryName", categoryName ?? String.Empty },
                { "selectedOnly", selectedOnly },
                { "itemCount", items.Count },
                { "numericValueCount", numericCount },
                { "sum", total },
                { "unitKind", unitKind ?? String.Empty },
                { "details", details },
                { "detailsTruncated", numericCount > details.Count }
            };
        }

        private static bool TryGetNumber(VariantData value, out double number, out string unitKind)
        {
            number = 0.0;
            unitKind = "number";
            if (value == null || value.IsNone)
                return false;
            if (value.IsDoubleArea)
            {
                number = value.ToDoubleArea();
                unitKind = "area";
                return true;
            }
            if (value.IsDoubleVolume)
            {
                number = value.ToDoubleVolume();
                unitKind = "volume";
                return true;
            }
            if (value.IsDoubleLength)
            {
                number = value.ToDoubleLength();
                unitKind = "length";
                return true;
            }
            if (value.IsDoubleAngle)
            {
                number = value.ToDoubleAngle();
                unitKind = "angle";
                return true;
            }
            if (value.IsAnyDouble)
            {
                number = value.ToAnyDouble();
                return true;
            }
            if (value.IsInt32)
            {
                number = value.ToInt32();
                return true;
            }
            return false;
        }

        private static object GetSelection()
        {
            Document document = GetDocument(true);
            var selected = new List<object>();
            foreach (ModelItem item in document.CurrentSelection.SelectedItems)
                selected.Add(DescribeItem(item));
            return new Dictionary<string, object>
            {
                { "count", selected.Count },
                { "items", selected }
            };
        }

        private static object SetSelection(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            List<ModelItem> items = ResolveItems(document, input);
            var selection = new ModelItemCollection();
            selection.AddRange(items);
            document.CurrentSelection.CopyFrom(selection);
            return new Dictionary<string, object> { { "selectedCount", items.Count } };
        }

        private static object SetVisibility(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            List<ModelItem> items = ResolveItems(document, input);
            bool hidden = GetBool(input, "hidden", true);
            document.Models.SetHidden(items, hidden);
            return new Dictionary<string, object>
            {
                { "itemCount", items.Count },
                { "hidden", hidden }
            };
        }

        private static object UnhideAll()
        {
            Document document = GetDocument(true);
            document.Models.ResetAllHidden();
            return new Dictionary<string, object> { { "hiddenItemsReset", true } };
        }

        private static object ListViewpoints()
        {
            Document document = GetDocument(true);
            var items = FlattenSavedItems(document.SavedViewpoints.Value);
            var result = new List<object>();
            foreach (SavedItem item in items)
            {
                if (item is SavedViewpoint)
                    result.Add(DescribeSavedItem(item));
            }
            return new Dictionary<string, object> { { "viewpoints", result }, { "count", result.Count } };
        }

        private static object CreateViewpoint(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            string name = GetString(input, "name", true);
            if (name.Length > 120)
                throw new ArgumentException("Viewpoint name must be 120 characters or fewer.");
            var before = new HashSet<Guid>(FlattenSavedItems(document.SavedViewpoints.Value).Select(x => x.Guid));
            SavedViewpoint viewpoint = document.SavedViewpoints.CaptureRuntimeOverrides();
            viewpoint.DisplayName = name;
            document.SavedViewpoints.AddCopy(viewpoint);
            SavedItem added = FlattenSavedItems(document.SavedViewpoints.Value)
                .FirstOrDefault(x => !before.Contains(x.Guid) && String.Equals(x.DisplayName, name, StringComparison.Ordinal));
            if (added == null)
                throw new InvalidOperationException("Navisworks did not add the new viewpoint.");
            return DescribeSavedItem(added);
        }

        private static object ActivateViewpoint(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            SavedItem item = FindSavedItem(document.SavedViewpoints.Value, GetString(input, "viewpointGuid", true));
            if (!(item is SavedViewpoint))
                throw new ArgumentException("The requested saved item is not a viewpoint.");
            document.SavedViewpoints.CurrentSavedViewpoint = item;
            return DescribeSavedItem(item);
        }

        private static object RenameViewpoint(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            SavedItem item = FindSavedItem(document.SavedViewpoints.Value, GetString(input, "viewpointGuid", true));
            if (!(item is SavedViewpoint))
                throw new ArgumentException("The requested saved item is not a viewpoint.");
            string name = GetString(input, "name", true);
            document.SavedViewpoints.EditDisplayName(item, name);
            return DescribeSavedItem(item);
        }

        private static object ListSelectionSets()
        {
            Document document = GetDocument(true);
            var items = FlattenSavedItems(document.SelectionSets.Value);
            var result = new List<object>();
            foreach (SavedItem item in items)
            {
                if (item is SelectionSet)
                {
                    SelectionSet set = (SelectionSet)item;
                    result.Add(new Dictionary<string, object>
                    {
                        { "guid", set.Guid.ToString() },
                        { "name", set.DisplayName ?? String.Empty },
                        { "isSearchSet", set.HasSearch },
                        { "itemCount", set.HasExplicitModelItems ? set.ExplicitModelItems.Count : -1 }
                    });
                }
            }
            return new Dictionary<string, object> { { "selectionSets", result }, { "count", result.Count } };
        }

        private static object CreateSelectionSet(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            string name = GetString(input, "name", true);
            ModelItemCollection current = document.CurrentSelection.SelectedItems;
            if (current.Count == 0)
                throw new InvalidOperationException("Select one or more items before creating a selection set.");
            if (name.Length > 120)
                throw new ArgumentException("Selection set name must be 120 characters or fewer.");

            var before = new HashSet<Guid>(FlattenSavedItems(document.SelectionSets.Value).Select(x => x.Guid));
            var selectionSet = new SelectionSet(new ModelItemCollection(current));
            selectionSet.DisplayName = name;
            document.SelectionSets.AddCopy(selectionSet);
            SavedItem added = FlattenSavedItems(document.SelectionSets.Value)
                .FirstOrDefault(x => !before.Contains(x.Guid) && String.Equals(x.DisplayName, name, StringComparison.Ordinal));
            if (added == null)
                throw new InvalidOperationException("Navisworks did not add the selection set.");
            return new Dictionary<string, object>
            {
                { "guid", added.Guid.ToString() },
                { "name", added.DisplayName },
                { "itemCount", ((SelectionSet)added).ExplicitModelItems.Count }
            };
        }

        private static object ApplySelectionSet(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            SavedItem item = FindSavedItem(document.SelectionSets.Value, GetString(input, "selectionSetGuid", true));
            if (!(item is SelectionSet))
                throw new ArgumentException("The requested saved item is not a selection set.");
            SelectionSet set = (SelectionSet)item;
            ModelItemCollection selected;
            if (set.HasExplicitModelItems)
                selected = set.ExplicitModelItems;
            else if (set.HasSearch)
                selected = set.Search.FindAll(document, false);
            else
                selected = new ModelItemCollection();
            document.CurrentSelection.CopyFrom(selected);
            return new Dictionary<string, object>
            {
                { "selectionSet", set.DisplayName },
                { "selectedCount", selected.Count }
            };
        }

        private static object DeleteSelectionSet(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            SavedItem item = FindSavedItem(document.SelectionSets.Value, GetString(input, "selectionSetGuid", true));
            if (!(item is SelectionSet))
                throw new ArgumentException("The requested saved item is not a selection set.");
            if (item.IsReadOnly)
                throw new InvalidOperationException("The selection set is read-only.");
            bool removed = document.SelectionSets.Remove(item);
            if (!removed)
                throw new InvalidOperationException("Navisworks did not remove the selection set.");
            return new Dictionary<string, object> { { "deletedGuid", item.Guid.ToString() } };
        }

        private static List<ClashTest> GetClashTests(Document document)
        {
            DocumentClash clash = DocumentExtensions.GetClash(document);
            if (clash == null || clash.TestsData == null)
                return new List<ClashTest>();
            var tests = new List<ClashTest>();
            AddClashTests(clash.TestsData.Tests, tests);
            return tests;
        }

        private static void AddClashTests(IEnumerable<SavedItem> items, List<ClashTest> tests)
        {
            foreach (SavedItem item in items)
            {
                if (item is ClashTest)
                    tests.Add((ClashTest)item);
                else if (item is GroupItem)
                    AddClashTests(((GroupItem)item).Children, tests);
            }
        }

        private static object ListClashTests()
        {
            Document document = GetDocument(true);
            List<ClashTest> tests = GetClashTests(document);
            var result = new List<object>();
            foreach (ClashTest test in tests)
            {
                DateTime? lastRun = test.LastRun;
                result.Add(new Dictionary<string, object>
                {
                    { "guid", test.Guid.ToString() },
                    { "name", test.DisplayName ?? String.Empty },
                    { "testType", test.TestType.ToString() },
                    { "status", test.Status.ToString() },
                    { "tolerance", test.Tolerance },
                    { "lastRun", lastRun.HasValue ? lastRun.Value.ToString("o") : String.Empty },
                    { "resultCount", test.Children.Count }
                });
            }
            return new Dictionary<string, object> { { "tests", result }, { "count", result.Count } };
        }

        private static object GetClashResults(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            Guid testGuid = ParseGuid(GetString(input, "testGuid", true), "testGuid");
            int limit = GetInt(input, "limit", 100);
            if (limit < 1 || limit > 500)
                throw new ArgumentOutOfRangeException("limit", "Limit must be between 1 and 500.");
            ClashTest test = GetClashTests(document).FirstOrDefault(x => x.Guid == testGuid);
            if (test == null)
                throw new ArgumentException("Clash test was not found.");

            var results = new List<object>();
            AddClashResults(test.Children, results, limit);
            return new Dictionary<string, object>
            {
                { "testGuid", test.Guid.ToString() },
                { "testName", test.DisplayName },
                { "results", results },
                { "count", results.Count },
                { "truncated", results.Count >= limit }
            };
        }

        private static void AddClashResults(IEnumerable<SavedItem> items, List<object> results, int limit)
        {
            foreach (SavedItem item in items)
            {
                if (item is ClashResult)
                {
                    ClashResult clashResult = (ClashResult)item;
                    results.Add(DescribeClashResult(clashResult));
                    if (results.Count >= limit)
                        return;
                }
                else if (item is GroupItem)
                {
                    AddClashResults(((GroupItem)item).Children, results, limit);
                    if (results.Count >= limit)
                        return;
                }
            }
        }

        private static object CreateClashTest(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            string name = GetString(input, "name", true);
            string setAName = GetString(input, "selectionSetA", true);
            string setBName = GetString(input, "selectionSetB", true);
            string testTypeName = GetString(input, "testType", false);
            double tolerance = GetDouble(input, "tolerance", 0.0);
            if (tolerance < 0.0)
                throw new ArgumentOutOfRangeException("tolerance", "Tolerance cannot be negative.");

            SelectionSet setA = FindSelectionSetByName(document, setAName);
            SelectionSet setB = FindSelectionSetByName(document, setBName);
            if (!setA.HasExplicitModelItems || setA.ExplicitModelItems.Count == 0 ||
                !setB.HasExplicitModelItems || setB.ExplicitModelItems.Count == 0)
                throw new InvalidOperationException("Both clash selections must be non-empty explicit selection sets.");

            var test = new ClashTest();
            test.DisplayName = name;
            test.TestType = ParseClashTestType(testTypeName);
            test.Tolerance = tolerance;
            test.SelectionA.Selection.CopyFrom(new Selection(new ModelItemCollection(setA.ExplicitModelItems)));
            test.SelectionB.Selection.CopyFrom(new Selection(new ModelItemCollection(setB.ExplicitModelItems)));

            DocumentClashTests data = DocumentExtensions.GetClash(document).TestsData;
            var before = new HashSet<Guid>(GetClashTests(document).Select(x => x.Guid));
            data.TestsAddCopy(test);
            ClashTest added = GetClashTests(document)
                .FirstOrDefault(x => !before.Contains(x.Guid) && String.Equals(x.DisplayName, name, StringComparison.Ordinal));
            if (added == null)
                throw new InvalidOperationException("Navisworks did not add the clash test.");
            return new Dictionary<string, object>
            {
                { "guid", added.Guid.ToString() },
                { "name", added.DisplayName },
                { "testType", added.TestType.ToString() },
                { "tolerance", added.Tolerance }
            };
        }

        private static object UpdateClashTest(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            Guid testGuid = ParseGuid(GetString(input, "testGuid", true), "testGuid");
            ClashTest original = GetClashTests(document).FirstOrDefault(x => x.Guid == testGuid);
            if (original == null)
                throw new ArgumentException("Clash test was not found.");
            if (original.IsReadOnly)
                throw new InvalidOperationException("The clash test is read-only.");

            ClashTest copy = (ClashTest)original.CreateCopy();
            object toleranceValue;
            if (input.TryGetValue("tolerance", out toleranceValue) && toleranceValue != null)
            {
                double tolerance = Convert.ToDouble(toleranceValue);
                if (tolerance < 0.0)
                    throw new ArgumentOutOfRangeException("tolerance", "Tolerance cannot be negative.");
                copy.Tolerance = tolerance;
            }
            string testTypeName = GetString(input, "testType", false);
            if (!String.IsNullOrEmpty(testTypeName))
                copy.TestType = ParseClashTestType(testTypeName);

            DocumentClashTests data = DocumentExtensions.GetClash(document).TestsData;
            data.TestsEditTestFromCopy(original, copy);
            string name = GetString(input, "name", false);
            if (!String.IsNullOrEmpty(name))
                data.TestsEditDisplayName(original, name);

            ClashTest updated = GetClashTests(document).FirstOrDefault(x => x.Guid == testGuid);
            return new Dictionary<string, object>
            {
                { "guid", updated == null ? testGuid.ToString() : updated.Guid.ToString() },
                { "name", updated == null ? name : updated.DisplayName },
                { "testType", updated == null ? copy.TestType.ToString() : updated.TestType.ToString() },
                { "tolerance", updated == null ? copy.Tolerance : updated.Tolerance }
            };
        }

        private static object RunClashTest(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            Guid testGuid = ParseGuid(GetString(input, "testGuid", true), "testGuid");
            ClashTest test = GetClashTests(document).FirstOrDefault(x => x.Guid == testGuid);
            if (test == null)
                throw new ArgumentException("Clash test was not found.");
            if (test.IsReadOnly)
                throw new InvalidOperationException("The clash test is read-only.");
            DocumentExtensions.GetClash(document).TestsData.TestsRunTest(test);
            return new Dictionary<string, object>
            {
                { "guid", test.Guid.ToString() },
                { "name", test.DisplayName },
                { "status", test.Status.ToString() },
                { "resultCount", test.Children.Count }
            };
        }

        private static object UpdateClashResult(Dictionary<string, object> input)
        {
            Document document = GetDocument(true);
            Guid resultGuid = ParseGuid(GetString(input, "resultGuid", true), "resultGuid");
            ClashResult result = FindClashResult(document, resultGuid);
            if (result == null)
                throw new ArgumentException("Clash result was not found.");

            DocumentClashTests data = DocumentExtensions.GetClash(document).TestsData;
            string statusName = GetString(input, "status", false);
            if (!String.IsNullOrEmpty(statusName))
            {
                ClashResultStatus status;
                try
                {
                    status = (ClashResultStatus)Enum.Parse(typeof(ClashResultStatus), statusName, true);
                }
                catch (ArgumentException)
                {
                    throw new ArgumentException("Status must be New, Active, Reviewed, Approved or Resolved.");
                }
                data.TestsEditResultStatus(result, status);
            }

            string description = GetString(input, "description", false);
            if (description != null)
                data.TestsEditResultDescription(result, description);
            string assignedTo = GetString(input, "assignedTo", false);
            if (assignedTo != null)
                data.TestsEditResultAssignedTo(result, assignedTo);
            return DescribeClashResult(result);
        }

        private static ClashResult FindClashResult(Document document, Guid guid)
        {
            foreach (ClashTest test in GetClashTests(document))
            {
                ClashResult result = FindClashResultInItems(test.Children, guid);
                if (result != null)
                    return result;
            }
            return null;
        }

        private static ClashResult FindClashResultInItems(IEnumerable<SavedItem> items, Guid guid)
        {
            foreach (SavedItem item in items)
            {
                if (item is ClashResult && item.Guid == guid)
                    return (ClashResult)item;
                if (item is GroupItem)
                {
                    ClashResult nested = FindClashResultInItems(((GroupItem)item).Children, guid);
                    if (nested != null)
                        return nested;
                }
            }
            return null;
        }

        private static object DescribeClashResult(ClashResult result)
        {
            return new Dictionary<string, object>
            {
                { "guid", result.Guid.ToString() },
                { "name", result.DisplayName ?? String.Empty },
                { "status", result.Status.ToString() },
                { "description", result.Description ?? String.Empty },
                { "distance", result.Distance },
                { "assignedTo", result.AssignedTo ?? String.Empty },
                { "item1", result.Item1 == null ? null : DescribeItem(result.Item1) },
                { "item2", result.Item2 == null ? null : DescribeItem(result.Item2) }
            };
        }

        private static ClashTestType ParseClashTestType(string value)
        {
            if (String.IsNullOrEmpty(value))
                return ClashTestType.Hard;
            try
            {
                return (ClashTestType)Enum.Parse(typeof(ClashTestType), value, true);
            }
            catch (ArgumentException)
            {
                throw new ArgumentException("Test type must be Hard, HardConservative, Clearance, Duplicate or Custom.");
            }
        }

        private static SelectionSet FindSelectionSetByName(Document document, string name)
        {
            List<SelectionSet> matches = FlattenSavedItems(document.SelectionSets.Value)
                .Where(x => x is SelectionSet && String.Equals(x.DisplayName, name, StringComparison.OrdinalIgnoreCase))
                .Cast<SelectionSet>()
                .ToList();
            if (matches.Count == 0)
                throw new ArgumentException("Selection set not found: " + name);
            if (matches.Count > 1)
                throw new ArgumentException("More than one selection set has that name; use a unique name.");
            return matches[0];
        }

        private static List<SavedItem> FlattenSavedItems(IEnumerable<SavedItem> items)
        {
            var result = new List<SavedItem>();
            AddSavedItems(items, result);
            return result;
        }

        private static void AddSavedItems(IEnumerable<SavedItem> items, List<SavedItem> result)
        {
            foreach (SavedItem item in items)
            {
                result.Add(item);
                if (item is GroupItem)
                    AddSavedItems(((GroupItem)item).Children, result);
            }
        }

        private static SavedItem FindSavedItem(IEnumerable<SavedItem> items, string id)
        {
            Guid guid;
            if (!Guid.TryParse(id, out guid))
                throw new ArgumentException("A valid saved item GUID is required.");
            SavedItem item = FlattenSavedItems(items).FirstOrDefault(x => x.Guid == guid);
            if (item == null)
                throw new ArgumentException("Saved item was not found: " + id);
            return item;
        }

        private static object DescribeSavedItem(SavedItem item)
        {
            return new Dictionary<string, object>
            {
                { "guid", item.Guid.ToString() },
                { "name", item.DisplayName ?? String.Empty },
                { "type", item.GetType().Name },
                { "isReadOnly", item.IsReadOnly }
            };
        }

        private static object DescribeItem(ModelItem item)
        {
            return new Dictionary<string, object>
            {
                { "guid", item.InstanceGuid.ToString() },
                { "name", item.DisplayName ?? String.Empty },
                { "path", GetItemPath(item) }
            };
        }

        private static string GetItemPath(ModelItem item)
        {
            var names = new List<string>();
            ModelItem current = item;
            int depth = 0;
            while (current != null && depth < 64)
            {
                if (!String.IsNullOrEmpty(current.DisplayName))
                    names.Add(current.DisplayName);
                current = current.Parent;
                depth++;
            }
            names.Reverse();
            return String.Join(" / ", names.ToArray());
        }

        private static object VariantToJson(VariantData value)
        {
            if (value == null || value.IsNone)
                return null;
            if (value.IsBoolean)
                return value.ToBoolean();
            if (value.IsInt32)
                return value.ToInt32();
            if (value.IsDoubleArea)
                return new Dictionary<string, object> { { "value", value.ToDoubleArea() }, { "unitKind", "area" } };
            if (value.IsDoubleVolume)
                return new Dictionary<string, object> { { "value", value.ToDoubleVolume() }, { "unitKind", "volume" } };
            if (value.IsDoubleLength)
                return new Dictionary<string, object> { { "value", value.ToDoubleLength() }, { "unitKind", "length" } };
            if (value.IsDoubleAngle)
                return new Dictionary<string, object> { { "value", value.ToDoubleAngle() }, { "unitKind", "angle" } };
            if (value.IsAnyDouble)
                return value.ToAnyDouble();
            if (value.IsDateTime)
                return value.ToDateTime().ToString("o");
            if (value.IsIdentifierString)
                return value.ToIdentifierString();
            if (value.IsDisplayString)
                return value.ToDisplayString();
            return value.ToString();
        }

        private static string VariantToText(VariantData value)
        {
            if (value == null || value.IsNone)
                return String.Empty;
            if (value.IsDisplayString)
                return value.ToDisplayString() ?? String.Empty;
            if (value.IsIdentifierString)
                return value.ToIdentifierString() ?? String.Empty;
            return value.ToString() ?? String.Empty;
        }

        private static Guid ParseGuid(string value, string argumentName)
        {
            Guid guid;
            if (!Guid.TryParse(value, out guid))
                throw new ArgumentException(argumentName + " must be a valid GUID.");
            return guid;
        }

        private static string GetString(Dictionary<string, object> input, string name, bool required)
        {
            object value;
            if (!input.TryGetValue(name, out value) || value == null)
            {
                if (required)
                    throw new ArgumentException("Missing required argument: " + name);
                return null;
            }
            string text = Convert.ToString(value);
            if (required && String.IsNullOrWhiteSpace(text))
                throw new ArgumentException("Argument cannot be empty: " + name);
            return text;
        }

        private static List<string> GetStringList(object input, string name)
        {
            var values = input as Dictionary<string, object>;
            object raw;
            if (values == null || !values.TryGetValue(name, out raw) || raw == null)
                throw new ArgumentException("Missing required argument: " + name);
            if (raw is string)
                throw new ArgumentException(name + " must be an array of GUID strings.");
            var enumerable = raw as IEnumerable;
            if (enumerable == null)
                throw new ArgumentException(name + " must be an array of GUID strings.");
            var result = new List<string>();
            foreach (object value in enumerable)
            {
                if (value == null)
                    throw new ArgumentException(name + " cannot contain null values.");
                result.Add(Convert.ToString(value));
            }
            return result;
        }

        private static int GetInt(Dictionary<string, object> input, string name, int defaultValue)
        {
            object value;
            return input.TryGetValue(name, out value) && value != null
                ? Convert.ToInt32(value)
                : defaultValue;
        }

        private static double GetDouble(Dictionary<string, object> input, string name, double defaultValue)
        {
            object value;
            return input.TryGetValue(name, out value) && value != null
                ? Convert.ToDouble(value)
                : defaultValue;
        }

        private static bool GetBool(Dictionary<string, object> input, string name, bool defaultValue)
        {
            object value;
            return input.TryGetValue(name, out value) && value != null
                ? Convert.ToBoolean(value)
                : defaultValue;
        }

        private sealed class HttpRequest
        {
            public string Method;
            public string Path;
            public Dictionary<string, string> Headers;
            public string Body;
        }
    }
}
