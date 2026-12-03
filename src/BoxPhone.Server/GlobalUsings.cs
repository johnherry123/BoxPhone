// ===========================================================================
// BoxPhone.Server — Global Usings
// ===========================================================================
global using System;
global using System.Buffers;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Net.WebSockets;
global using System.Text;
global using System.Threading;
global using System.Threading.Tasks;
global using Microsoft.Extensions.Logging;
global using BoxPhone.Shared.Abstractions;
global using BoxPhone.Shared.Models;
global using BoxPhone.Shared.Security;
global using BoxPhone.Runtime.Actors;
global using BoxPhone.Vision;
global using BoxPhone.Runtime.Humanizer;
global using BoxPhone.Android.Scrcpy;
global using BoxPhone.Application.Abstractions;
global using BoxPhone.Application.Auth;
global using BoxPhone.Application.Services;
global using BoxPhone.Application.Orders;
global using BoxPhone.Application.SessionReset;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoxPhone.Tests")]
