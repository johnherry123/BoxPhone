// ===========================================================================
// BoxPhone.Application - Global Usings
// ===========================================================================
global using System;
global using System.Buffers;
global using System.Collections.Generic;
global using System.IO;
global using System.Linq;
global using System.Text;
global using System.Threading;
global using System.Threading.Channels;
global using System.Threading.Tasks;
global using Microsoft.Extensions.Configuration;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Hosting;
global using Microsoft.Extensions.Logging;
global using BoxPhone.Shared.Abstractions;
global using BoxPhone.Shared.Models;
global using BoxPhone.Shared.Security;
global using BoxPhone.Runtime.Actors;
global using BoxPhone.Vision;
global using BoxPhone.Android.Scrcpy;
global using BoxPhone.Application.Abstractions;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoxPhone.Tests")]
[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("BoxPhone.Server")]
