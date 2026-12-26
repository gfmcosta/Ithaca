using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
namespace Ithaca.Executor;

public record Candidate(string Key, string Label);
public record Draft(List<Candidate> Candidates, string Chosen, string Dockerfile, string? DataPath, int? MemoryMb, List<string> Notes);

/// Works out what a repository contains and writes a Dockerfile for it. Plain rules over a few files: no AI, no code leaves the VM.
public partial class Templates(IReadOnlyList<string> tree, Func<string, Task<string?>> read, int port)
{
    record Found(string Kind, string Path, string Label);
    const string Uid = "1654";
    readonly List<string> notes = []; string? dataPath; int? memory;

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9 ._/()@+-]*\z")] private static partial Regex SafeRx();
    [GeneratedRegex(@"(^|/)(node_modules|bin|obj|vendor|dist|build|\.git|packages|\.venv|venv)/")] private static partial Regex SkipRx();
    [GeneratedRegex(@"^\s*(\w+)\s*(?::[^=]+)?=\s*(FastAPI|Flask)\s*\(", RegexOptions.Multiline)] private static partial Regex PyAppRx();
    [GeneratedRegex(@"\d+")] private static partial Regex NumberRx();

    static string Dir(string p) => p.Contains('/') ? p[..p.LastIndexOf('/')] : ".";
    static string Name(string p) => p[(p.LastIndexOf('/') + 1)..];
    static string In(string dir, string file) => dir == "." ? file : $"{dir}/{file}";
    bool Has(string p) => tree.Contains(p);

    public async Task<Draft> Write(string? wanted)
    {
        var found = await Detect();
        if (found.Count == 0) throw new UserError(tree.Any(p => p.EndsWith("AndroidManifest.xml"))
            ? "This is an Android app: it runs on phones, so there is nothing to deploy here."
            : "Could not tell what this project is. Supported: ASP.NET Core, Node (Next.js, Angular, React, Vue, Express...), Python, PHP, Java, Go and plain HTML. You can still write a Dockerfile by hand.", 422);
        var f = found.FirstOrDefault(x => $"{x.Kind}:{x.Path}" == wanted) ?? found[0];
        var text = f.Kind switch
        {
            "dotnet" => await DotNet(f.Path), "node" => await Node(f.Path), "python" => await Python(f.Path), "php" => await Php(f.Path),
            "maven" => await Java(f.Path, true), "gradle" => await Java(f.Path, false), "go" => await Go(f.Path), _ => Static(f.Path)
        };
        if (found.Count > 1) notes.Insert(0, "This repository has more than one project. One app runs one of them: check that the right one is selected.");
        return new(found.Select(x => new Candidate($"{x.Kind}:{x.Path}", x.Label)).ToList(), $"{f.Kind}:{f.Path}", text.ReplaceLineEndings("\n").Trim() + "\n", dataPath, memory, notes);
    }

    async Task<List<Found>> Detect()
    {
        var files = tree.Where(p => SafeRx().IsMatch(p) && !SkipRx().IsMatch(p)).OrderBy(p => p.Count(c => c == '/')).ThenBy(p => p).ToList();
        var r = new List<Found>();
        foreach (var p in files.Where(p => p.EndsWith(".csproj")).Take(30))
        {
            var x = Xml(await read(p)); if (x is null) continue;
            var sdk = (string?)x.Root!.Attribute("Sdk") ?? "";
            if (sdk is "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.BlazorWebAssembly") r.Add(new("dotnet", p, $"{(sdk.EndsWith("Web") ? "ASP.NET Core" : "Blazor WebAssembly")}: {p}"));
        }
        foreach (var p in files.Where(p => Name(p) == "package.json" && !p.Contains("wwwroot/")).Take(20))
            if (await NodeKind(p) is { } k) r.Add(new("node", p, $"{k}: {p}"));
        foreach (var d in files.Where(p => Name(p) is "requirements.txt" or "manage.py" or "pyproject.toml").Select(Dir).Distinct().Take(5)) r.Add(new("python", d, $"Python: {(d == "." ? "repository root" : d)}"));
        foreach (var p in files.Where(p => Name(p) == "composer.json").Take(5)) r.Add(new("php", Dir(p), $"PHP: {p}"));
        if (!r.Any(x => x.Kind == "php") && files.FirstOrDefault(p => Name(p) == "index.php") is { } php) r.Add(new("php", Name(Dir(php)) == "public" && Dir(php).Contains('/') ? Dir(Dir(php)) : Dir(php) == "public" ? "." : Dir(php), $"PHP: {php}"));
        if (files.FirstOrDefault(p => Name(p) == "pom.xml") is { } pom) r.Add(new("maven", Dir(pom), $"Java (Maven): {pom}"));
        if (!tree.Any(p => p.EndsWith("AndroidManifest.xml")) && files.FirstOrDefault(p => Name(p) is "build.gradle" or "build.gradle.kts") is { } gr) r.Add(new("gradle", Dir(gr), $"Java (Gradle): {gr}"));
        if (files.FirstOrDefault(p => Name(p) == "go.mod") is { } go) r.Add(new("go", Dir(go), $"Go: {go}"));
        if (r.Count == 0 && files.FirstOrDefault(p => Name(p) == "index.html") is { } html) r.Add(new("static", Dir(html), $"Plain HTML: {html}"));
        return r;
    }

    static XDocument? Xml(string? s) { try { return s is null ? null : XDocument.Parse(s.TrimStart('\uFEFF')); } catch { return null; } }
    static JsonElement? Json(string? s) { try { return s is null ? null : JsonDocument.Parse(s.TrimStart('\uFEFF'), new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }).RootElement; } catch { return null; } }

    // ---------- .NET ----------
    async Task<string> DotNet(string csproj)
    {
        var x = Xml(await read(csproj))!;
        string? Prop(XDocument? d, string n) => d?.Descendants().FirstOrDefault(e => e.Name.LocalName == n)?.Value.Trim();
        var tfm = Prop(x, "TargetFramework") ?? Prop(x, "TargetFrameworks");
        for (var d = Dir(csproj); tfm is null; d = Dir(d)) { if (Has(In(d, "Directory.Build.props"))) tfm = Prop(Xml(await read(In(d, "Directory.Build.props"))), "TargetFramework"); if (d == ".") break; }
        var version = (tfm ?? "").Split(';').Select(t => Regex.Match(t, @"\Anet(\d+\.\d+)")).Where(m => m.Success).Select(m => m.Groups[1].Value).OrderBy(v => double.Parse(v)).LastOrDefault();
        if (version is null) throw new UserError($"{csproj} targets {tfm ?? "no known version"}. Only .NET 5 and later are supported.", 422);
        if (double.Parse(version) < 8) notes.Add($".NET {version} no longer gets security updates. It works, but upgrade the project when you can.");
        var dll = Prop(x, "AssemblyName") is { } an && Regex.IsMatch(an, @"\A[A-Za-z0-9_.-]+\z") ? an : Name(csproj)[..^".csproj".Length];
        var packages = x.Descendants().Where(e => e.Name.LocalName == "PackageReference").Select(e => (string?)e.Attribute("Include") ?? "").ToList();
        if (x.ToString().Contains("npm ")) notes.Add("The project runs npm when it is published, and this build image has no Node. Deploy the front end as a separate app, or add Node to the build stage.");
        var build = $"""
            # Generated by Ithaca: ASP.NET Core, .NET {version}
            FROM mcr.microsoft.com/dotnet/sdk:{version} AS build
            WORKDIR /src
            COPY . .
            # A pinned SDK version could be missing from this image.
            RUN rm -f global.json && dotnet publish "{csproj}" -c Release -o /out
            """;
        if ((string?)x.Root!.Attribute("Sdk") == "Microsoft.NET.Sdk.BlazorWebAssembly") return build + "\n\n" + Nginx("/out/wwwroot", "build");
        if (packages.Any(p => p.Contains("Sqlite", StringComparison.OrdinalIgnoreCase)))
        {
            dataPath = "/app/data";
            var names = new List<string>();
            foreach (var s in new[] { "appsettings.json", "appsettings.Development.json" })
                if (Json(await read(In(Dir(csproj), s))) is { ValueKind: JsonValueKind.Object } j && j.TryGetProperty("ConnectionStrings", out var cs) && cs.ValueKind == JsonValueKind.Object) names.AddRange(cs.EnumerateObject().Select(p => p.Name));
            notes.Add($"Uses SQLite. To keep the database between deploys, add the variable ConnectionStrings__{names.FirstOrDefault() ?? "DefaultConnection"} with the value Data Source=/app/data/app.db in Settings.");
        }
        if (packages.Any(p => p.Contains("SqlServer") || p.Contains("Npgsql") || p.Contains("MySql", StringComparison.OrdinalIgnoreCase))) notes.Add("Uses a database server. Ithaca does not create one: point the connection string to it with a variable in Settings.");
        return build + $"""


            FROM mcr.microsoft.com/dotnet/aspnet:{version}
            WORKDIR /app
            COPY --from=build --chown={Uid}:{Uid} /out .
            RUN mkdir -p /app/data && chown {Uid}:{Uid} /app /app/data
            ENV ASPNETCORE_URLS=http://+:{port}
            EXPOSE {port}
            USER {Uid}
            ENTRYPOINT ["dotnet", "{dll}.dll"]
            """;
    }

    // ---------- Node ----------
    static bool Dep(JsonElement j, string n) => new[] { "dependencies", "devDependencies" }.Any(k => j.TryGetProperty(k, out var d) && d.ValueKind == JsonValueKind.Object && d.TryGetProperty(n, out _));
    static string? Script(JsonElement j, string n) => j.TryGetProperty("scripts", out var s) && s.ValueKind == JsonValueKind.Object && s.TryGetProperty(n, out var v) ? v.GetString() : null;
    async Task<string?> NodeKind(string p)
    {
        if (Json(await read(p)) is not { ValueKind: JsonValueKind.Object } j) return null;
        if (Dep(j, "expo") || Dep(j, "react-native")) return null;
        if (Dep(j, "next")) return "Next.js"; if (Dep(j, "nuxt")) return "Nuxt"; if (Dep(j, "@nestjs/core")) return "NestJS"; if (Dep(j, "@angular/core")) return "Angular";
        if (new[] { "express", "fastify", "koa", "@hapi/hapi", "hono" }.Any(d => Dep(j, d)) && Script(j, "start") is not null) return "Node server";
        if (Dep(j, "vite") || Dep(j, "react-scripts") || Dep(j, "@vue/cli-service") || Dep(j, "astro")) return Dep(j, "vue") ? "Vue" : Dep(j, "react") ? "React" : "Static site";
        return Script(j, "start") is not null ? "Node" : null;
    }
    async Task<string> Node(string pkg)
    {
        var dir = Dir(pkg); var j = Json(await read(pkg))!.Value; var kind = (await NodeKind(pkg))!;
        var ver = 24;
        var asked = j.TryGetProperty("engines", out var en) && en.ValueKind == JsonValueKind.Object && en.TryGetProperty("node", out var nv) ? nv.GetString() : Has(In(dir, ".nvmrc")) ? await read(In(dir, ".nvmrc")) : null;
        if (asked is not null && !asked.Contains('>') && NumberRx().Match(asked) is { Success: true } m && int.Parse(m.Value) is >= 14 and <= 30 and var n) ver = n;
        var (locks, install, run) = Has(In(dir, "pnpm-lock.yaml")) ? ("pnpm-lock.yaml", "npm install -g pnpm && pnpm install --frozen-lockfile", "pnpm run")
            : Has(In(dir, "yarn.lock")) ? ("yarn.lock", "yarn install --frozen-lockfile", "yarn run")
            : Has(In(dir, "package-lock.json")) ? ("package-lock.json", "npm ci", "npm run") : ("", "npm install", "npm run");
        if (locks == "") notes.Add("There is no lock file, so each build may install newer packages. Commit package-lock.json.");
        if (Has(In(dir, ".npmrc"))) locks += " .npmrc";
        var src = dir == "." ? "" : dir + "/";
        var build = $"""
            # Generated by Ithaca: {kind}
            FROM node:{ver}-slim AS build
            WORKDIR /src
            COPY {JsonSerializer.Serialize(new[] { src + "package.json" }.Concat(locks.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(l => src + l)).Append("./"))}
            RUN {install}
            COPY ["{(dir == "." ? "." : dir)}", "./"]
            """;
        if (tree.Any(p => p.EndsWith("schema.prisma"))) { build = build.Replace($"RUN {install}\nCOPY [\"{(dir == "." ? "." : dir)}\", \"./\"]", $"RUN apt-get update && apt-get install -y openssl\nCOPY [\"{(dir == "." ? "." : dir)}\", \"./\"]\nRUN {install} && npx prisma generate"); notes.Add("Uses Prisma. Set DATABASE_URL in Settings, and run the migrations against that database yourself."); }
        var hasBuild = Script(j, "build") is not null;
        var exported = false;
        if (kind == "Next.js") foreach (var c in new[] { "next.config.js", "next.config.mjs", "next.config.ts" }) if (await read(In(dir, c)) is { } t && Regex.IsMatch(t, "output\\s*:\\s*['\"]export['\"]")) exported = true;
        if (kind is "Angular" or "Vue" or "React" or "Static site" || exported)
        {
            if (Dep(j, "@angular/ssr")) notes.Add("Uses Angular server-side rendering. This Dockerfile serves only the browser version.");
            notes.Add("Addresses of APIs are fixed when the site is built. Check that the code does not point to localhost.");
            return build + $"""

                RUN {run} build
                # The output folder changes between versions and tools: take the one with the main page.
                RUN page=$(find dist build out -name index.html -not -path '*/node_modules/*' 2>/dev/null | awk '{"{"}print length, $0{"}"}' | sort -n | head -1 | cut -d' ' -f2-) \
                 && test -n "$page" && mkdir /site && cp -r "$(dirname "$page")"/. /site/
                """ + "\n\n" + Nginx("/site", "build");
        }
        var cmd = kind switch
        {
            "Next.js" => """["npx", "next", "start"]""", "Nuxt" => """["node", ".output/server/index.mjs"]""",
            _ => Script(j, "start:prod") is not null ? """["npm", "run", "start:prod"]""" : """["npm", "start"]"""
        };
        if (kind == "Next.js") memory = 512;
        if (kind is "Node" or "Node server" or "NestJS") notes.Add($"The server must listen on process.env.PORT (Ithaca sets it to {port}) and not only on localhost.");
        return build + (hasBuild ? $"\nRUN {run} build" : "") + $"""


            FROM node:{ver}-slim
            {(tree.Any(p => p.EndsWith("schema.prisma")) ? "RUN apt-get update && apt-get install -y openssl && rm -rf /var/lib/apt/lists/*\n" : "")}WORKDIR /app
            COPY --from=build --chown=node:node /src .
            RUN mkdir -p /app/data && chown node:node /app /app/data
            ENV NODE_ENV=production HOSTNAME=0.0.0.0 HOST=0.0.0.0 PORT={port}
            EXPOSE {port}
            USER node
            CMD {cmd}
            """;
    }

    string Nginx(string from, string? stage, bool spa = true) => $$"""
        FROM nginxinc/nginx-unprivileged:alpine
        COPY {{(stage is null ? "" : $"--from={stage} ")}}["{{from}}", "/usr/share/nginx/html"]
        COPY <<'CONF' /etc/nginx/conf.d/default.conf
        server {
          listen {{port}};
          root /usr/share/nginx/html;
          location / { try_files $uri $uri/ {{(spa ? "/index.html" : "=404")}}; }
        }
        CONF
        EXPOSE {{port}}
        """;
    string Static(string dir) => "# Generated by Ithaca: plain HTML\n" + Nginx(dir, null, false);

    // ---------- Python ----------
    async Task<string> Python(string dir)
    {
        string req = Has(In(dir, "requirements.txt")) ? "-r requirements.txt" : Has(In(dir, "pyproject.toml")) ? "." : "";
        var text = (await read(In(dir, "requirements.txt")) ?? await read(In(dir, "pyproject.toml")) ?? "").ToLowerInvariant();
        string cmd, extra = "";
        if (Has(In(dir, "manage.py")))
        {
            var prefix = dir == "." ? "" : dir + "/";
            var wsgi = tree.Where(p => p.StartsWith(prefix) && Name(p) == "wsgi.py" && !SkipRx().IsMatch(p)).Select(p => p[prefix.Length..]).OrderBy(p => p.Length).FirstOrDefault() ?? throw new UserError("Found manage.py but no wsgi.py.", 422);
            extra = " gunicorn"; cmd = $"""["gunicorn", "--bind", "0.0.0.0:{port}", "{wsgi[..^3].Replace('/', '.')}:application"]""";
            notes.Add("Django: add the public address to ALLOWED_HOSTS, and run migrate and collectstatic yourself or from the code.");
        }
        else
        {
            string? module = null, name = null, fw = null;
            foreach (var c in new[] { "main.py", "app.py", "server.py", "run.py", "wsgi.py", "app/main.py", "app/__init__.py", "src/main.py", "api/main.py" })
                if (await read(In(dir, c)) is { } code && PyAppRx().Match(code) is { Success: true } m) { module = c.Replace("/__init__.py", "").Replace(".py", "").Replace('/', '.'); name = m.Groups[1].Value; fw = m.Groups[2].Value; break; }
            if (fw == "FastAPI") { extra = " \"uvicorn[standard]\""; cmd = $"""["uvicorn", "{module}:{name}", "--host", "0.0.0.0", "--port", "{port}"]"""; }
            else if (fw == "Flask") { extra = " gunicorn"; cmd = $"""["gunicorn", "--bind", "0.0.0.0:{port}", "{module}:{name}"]"""; }
            else if (text.Contains("streamlit")) cmd = $"""["streamlit", "run", "{new[] { "app.py", "main.py", "streamlit_app.py" }.FirstOrDefault(f => Has(In(dir, f))) ?? "app.py"}", "--server.port={port}", "--server.address=0.0.0.0"]""";
            else { cmd = $"""["python", "{new[] { "main.py", "app.py", "server.py" }.FirstOrDefault(f => Has(In(dir, f))) ?? "main.py"}"]"""; notes.Add($"No known web framework found. The program must listen on 0.0.0.0, port {port}."); }
        }
        if (text.Contains("sqlite")) dataPath = "/app/data";
        return $"""
            # Generated by Ithaca: Python
            FROM python:3.13-slim
            ENV PYTHONUNBUFFERED=1 PYTHONDONTWRITEBYTECODE=1
            WORKDIR /app
            COPY ["{dir}", "./"]
            RUN pip install --no-cache-dir {(req + extra).Trim()}
            RUN mkdir -p /app/data && chown -R {Uid}:{Uid} /app
            EXPOSE {port}
            USER {Uid}
            CMD {cmd}
            """.Replace("RUN pip install --no-cache-dir \n", "");
    }

    // ---------- PHP ----------
    async Task<string> Php(string dir)
    {
        var composer = await read(In(dir, "composer.json")); var pub = Has(In(dir, "public/index.php"));
        if (composer?.Contains("laravel/framework") == true) notes.Add("Laravel: set APP_KEY and the database variables in Settings, and run the migrations yourself.");
        var stage = composer is null ? "" : $"""
            FROM composer:2 AS vendor
            WORKDIR /src
            COPY ["{dir}", "./"]
            RUN composer install --no-dev --optimize-autoloader --no-interaction --ignore-platform-reqs --no-scripts


            """;
        return $"""
            # Generated by Ithaca: PHP
            {stage}FROM php:8.4-apache
            RUN docker-php-ext-install pdo_mysql mysqli && a2enmod rewrite \
             && sed -i 's/Listen 80/Listen {port}/' /etc/apache2/ports.conf \
             && sed -i 's/:80>/:{port}>/; s#/var/www/html#/var/www/html{(pub ? "/public" : "")}#' /etc/apache2/sites-available/000-default.conf \
             && sed -i 's/AllowOverride None/AllowOverride All/' /etc/apache2/apache2.conf
            COPY --chown=www-data:www-data {(composer is null ? "" : "--from=vendor ")}["{(composer is null ? dir : "/src")}", "/var/www/html"]
            EXPOSE {port}
            USER www-data
            """;
    }

    // ---------- Java and Go ----------
    async Task<string> Java(string dir, bool maven)
    {
        var text = await read(In(dir, maven ? "pom.xml" : Has(In(dir, "build.gradle.kts")) ? "build.gradle.kts" : "build.gradle")) ?? "";
        var asked = Regex.Match(text, maven ? @"<(?:java\.version|maven\.compiler\.(?:release|source))>\s*(\d+)" : @"(?:JavaLanguageVersion\.of\(|JavaVersion\.VERSION_|sourceCompatibility\s*=\s*['""]?)(\d+)");
        var n = asked.Success && int.TryParse(asked.Groups[1].Value, out var parsed) ? parsed : 21;
        var v = n > 21 ? 25 : n > 17 ? 21 : 17;
        if (!text.Contains("spring-boot")) notes.Add($"Not a Spring Boot project. The jar must be runnable on its own and listen on port {port}.");
        return $"""
            # Generated by Ithaca: Java {v}
            FROM {(maven ? $"maven:3-eclipse-temurin-{v}" : $"gradle:jdk{v}")} AS build
            WORKDIR /src
            COPY ["{dir}", "./"]
            RUN {(maven ? "mvn -q -DskipTests package" : "gradle --no-daemon build -x test")}
            RUN cp "$(ls -S {(maven ? "target" : "build/libs")}/*.jar | grep -vE '(-plain|-sources|-javadoc)\.jar$' | head -1)" /app.jar

            FROM eclipse-temurin:{v}-jre
            WORKDIR /app
            COPY --from=build /app.jar app.jar
            RUN mkdir -p /app/data && chown {Uid}:{Uid} /app /app/data
            ENV SERVER_PORT={port} JAVA_TOOL_OPTIONS=-XX:MaxRAMPercentage=70
            EXPOSE {port}
            USER {Uid}
            ENTRYPOINT ["java", "-jar", "app.jar"]
            """.Also(() => memory = 512);
    }
    async Task<string> Go(string dir)
    {
        var prefix = dir == "." ? "" : dir + "/"; var v = Regex.Match(await read(In(dir, "go.mod")) ?? "", @"^go (\d+\.\d+)", RegexOptions.Multiline);
        var main = Has(prefix + "main.go") ? "." : "./" + (tree.Where(p => p.StartsWith(prefix + "cmd/") && Name(p) == "main.go").Select(p => Dir(p)[prefix.Length..]).FirstOrDefault() ?? ".");
        notes.Add($"The server must listen on port {port}. Ithaca sets the PORT variable.");
        return $"""
            # Generated by Ithaca: Go
            FROM golang:{(v.Success ? v.Groups[1].Value : "1")} AS build
            WORKDIR /src
            COPY ["{dir}", "./"]
            RUN CGO_ENABLED=0 go build -o /server {main} && mkdir /data

            FROM gcr.io/distroless/static-debian12
            WORKDIR /app
            COPY --from=build --chown={Uid}:{Uid} /src .
            COPY --from=build --chown={Uid}:{Uid} /data ./data
            COPY --from=build /server /server
            EXPOSE {port}
            USER {Uid}
            ENTRYPOINT ["/server"]
            """;
    }
}
static class Fluent { public static T Also<T>(this T v, Action a) { a(); return v; } }
