"""Plugin registry and safe loader for optional SimsOnline Command Center extensions.

Public installations (such as the standalone public code mirror) run with no
external extensions loaded. When private extension packages (for example
``tools.command_center_private``) exist in the workspace, ``load_private_plugins()``
imports them inside ``try/except ImportError`` and lets them register extra
tools, routes, A/B scorers, A/B track generators, A/B decision hooks,
dashboard tabs, snapshot providers, diagnostics, and error recovery hints.
"""

from __future__ import annotations

from dataclasses import dataclass
import importlib
import threading
from typing import Any, Callable


@dataclass(frozen=True)
class ExtraTab:
    """Dashboard tab contributed by an extension plugin."""

    id: str
    title: str
    endpoint: str
    description: str = ""
    icon: str = ""
    script: str = ""
    style: str = ""
    mount: str = ""

    def to_dict(self) -> dict[str, Any]:
        return {
            "id": self.id,
            "title": self.title,
            "endpoint": self.endpoint,
            "description": self.description,
            "icon": self.icon,
            "script": self.script,
            "style": self.style,
            "mount": self.mount,
        }


@dataclass(frozen=True)
class RouteSpec:
    """HTTP route contributed by an extension plugin."""

    method: str
    path: str
    handler: Callable[[Any, Any], tuple[int, Any] | Any]
    description: str = ""


class PluginRegistry:
    """Thread-safe registry for Command Center extension hooks."""

    def __init__(self) -> None:
        self._lock = threading.RLock()
        self._tools: list[Any] = []
        self._routes: dict[tuple[str, str], RouteSpec] = {}
        self._ab_scorers: dict[str, Callable[[Any], list[dict[str, Any]]]] = {}
        self._ab_track_generators: dict[str, Callable[[Any, dict[str, Any]], dict[str, Any]]] = {}
        self._ab_decision_hooks: list[Callable[[Any, dict[str, Any], dict[str, Any]], None]] = []
        self._extra_tabs: list[ExtraTab] = []
        self._snapshot_providers: dict[str, Callable[[Any], tuple[Any, list[dict[str, str]]] | Any]] = {}
        self._repo_providers: dict[str, Callable[[Any], Any]] = {}
        self._docs_providers: dict[str, Callable[[Any], Any]] = {}
        self._diagnostics: dict[str, tuple[str, ...]] = {}
        self._error_affordances: dict[str, Callable[[Any, dict[str, Any] | None, str], list[str] | str | None]] = {}
        self._stack_ports: list[tuple[str, str, int]] = []
        self._stack_exes: list[str] = []
        self._tool_request_handlers: tuple[
            Callable[..., dict[str, Any]],
            Callable[..., dict[str, Any]],
        ] | None = None
        self._loaded = False

    def clear_plugins(self) -> None:
        """Reset all dynamically registered plugins (intended for isolated unit tests)."""
        with self._lock:
            self._tools.clear()
            self._routes.clear()
            self._ab_scorers.clear()
            self._ab_track_generators.clear()
            self._ab_decision_hooks.clear()
            self._extra_tabs.clear()
            self._snapshot_providers.clear()
            self._repo_providers.clear()
            self._docs_providers.clear()
            self._diagnostics.clear()
            self._error_affordances.clear()
            self._stack_ports.clear()
            self._stack_exes.clear()
            self._tool_request_handlers = None
            self._loaded = False

    def register_tool(self, tool: Any) -> Any:
        with self._lock:
            existing = {getattr(t, "name", None) for t in self._tools}
            if getattr(tool, "name", None) in existing:
                return tool
            self._tools.append(tool)
            return tool

    def register_route(
        self,
        method: str,
        path: str,
        handler: Callable[[Any, Any], tuple[int, Any] | Any],
        description: str = "",
    ) -> RouteSpec:
        norm_method = method.strip().upper()
        norm_path = path.strip()
        spec = RouteSpec(method=norm_method, path=norm_path, handler=handler, description=description)
        with self._lock:
            self._routes[(norm_method, norm_path)] = spec
        return spec

    def register_ab_scorer(self, name: str, fn: Callable[[Any], list[dict[str, Any]]]) -> None:
        with self._lock:
            self._ab_scorers[name.strip()] = fn

    def register_ab_track_generator(
        self,
        kind: str,
        fn: Callable[[Any, dict[str, Any]], dict[str, Any]],
    ) -> None:
        with self._lock:
            self._ab_track_generators[kind.strip().lower()] = fn

    def register_ab_decision_hook(self, fn: Callable[[Any, dict[str, Any], dict[str, Any]], None]) -> None:
        with self._lock:
            if fn not in self._ab_decision_hooks:
                self._ab_decision_hooks.append(fn)

    def register_extra_tab(
        self,
        tab_id: str,
        title: str,
        endpoint: str,
        *,
        description: str = "",
        icon: str = "",
        script: str = "",
        style: str = "",
        mount: str = "",
    ) -> ExtraTab:
        tab = ExtraTab(
            id=tab_id.strip(),
            title=title.strip(),
            endpoint=endpoint.strip(),
            description=description,
            icon=icon,
            script=script.strip(),
            style=style.strip(),
            mount=mount.strip(),
        )
        with self._lock:
            self._extra_tabs = [t for t in self._extra_tabs if t.id != tab.id]
            self._extra_tabs.append(tab)
        return tab

    def register_snapshot_provider(
        self,
        key: str,
        fn: Callable[[Any], tuple[Any, list[dict[str, str]]] | Any],
    ) -> None:
        with self._lock:
            self._snapshot_providers[key.strip()] = fn

    def register_repo_provider(self, key: str, fn: Callable[[Any], Any]) -> None:
        with self._lock:
            self._repo_providers[key.strip()] = fn

    def register_docs_provider(self, key: str, fn: Callable[[Any], Any]) -> None:
        with self._lock:
            self._docs_providers[key.strip()] = fn

    def register_diagnostic(self, name: str, argv: tuple[str, ...]) -> None:
        from .safety import register_diagnostic as _register_safety_diag

        clean_name = name.strip()
        clean_argv = tuple(argv)
        with self._lock:
            self._diagnostics[clean_name] = clean_argv
        _register_safety_diag(clean_name, clean_argv)

    def register_error_affordance(
        self,
        tool_name: str,
        fn: Callable[[Any, dict[str, Any] | None, str], list[str] | str | None],
    ) -> None:
        with self._lock:
            self._error_affordances[tool_name.strip()] = fn

    def register_stack_port(self, name: str, host: str, port: int) -> None:
        item = (name.strip(), host.strip(), int(port))
        with self._lock:
            if item not in self._stack_ports:
                self._stack_ports.append(item)

    def register_stack_exe(self, exe_prefix: str) -> None:
        norm = exe_prefix.strip().lower()
        with self._lock:
            if norm and norm not in self._stack_exes:
                self._stack_exes.append(norm)

    def register_tool_request_handler(
        self,
        submit_fn: Callable[..., dict[str, Any]],
        list_fn: Callable[..., dict[str, Any]],
    ) -> None:
        with self._lock:
            self._tool_request_handlers = (submit_fn, list_fn)

    def tools(self) -> list[Any]:
        with self._lock:
            return list(self._tools)

    def get_route(self, method: str, path: str) -> RouteSpec | None:
        with self._lock:
            return self._routes.get((method.strip().upper(), path.strip()))

    def routes(self) -> list[RouteSpec]:
        with self._lock:
            return list(self._routes.values())

    def ab_scorers(self) -> dict[str, Callable[[Any], list[dict[str, Any]]]]:
        with self._lock:
            return dict(self._ab_scorers)

    def ab_track_generator(self, kind: str) -> Callable[[Any, dict[str, Any]], dict[str, Any]] | None:
        with self._lock:
            return self._ab_track_generators.get(kind.strip().lower())

    def ab_decision_hooks(self) -> list[Callable[[Any, dict[str, Any], dict[str, Any]], None]]:
        with self._lock:
            return list(self._ab_decision_hooks)

    def extra_tabs(self) -> list[ExtraTab]:
        with self._lock:
            return list(self._extra_tabs)

    def snapshot_providers(self) -> dict[str, Callable[[Any], tuple[Any, list[dict[str, str]]] | Any]]:
        with self._lock:
            return dict(self._snapshot_providers)

    def repo_providers(self) -> dict[str, Callable[[Any], Any]]:
        with self._lock:
            return dict(self._repo_providers)

    def docs_providers(self) -> dict[str, Callable[[Any], Any]]:
        with self._lock:
            return dict(self._docs_providers)

    def error_affordance(
        self, tool_name: str
    ) -> Callable[[Any, dict[str, Any] | None, str], list[str] | str | None] | None:
        with self._lock:
            return self._error_affordances.get(tool_name.strip())

    def stack_ports(self) -> list[tuple[str, str, int]]:
        with self._lock:
            return list(self._stack_ports)

    def stack_exes(self) -> list[str]:
        with self._lock:
            return list(self._stack_exes)

    def tool_request_handlers(
        self,
    ) -> tuple[Callable[..., dict[str, Any]], Callable[..., dict[str, Any]]] | None:
        with self._lock:
            return self._tool_request_handlers


REGISTRY = PluginRegistry()

register_tool = REGISTRY.register_tool
register_route = REGISTRY.register_route
register_ab_scorer = REGISTRY.register_ab_scorer
register_ab_track_generator = REGISTRY.register_ab_track_generator
register_ab_decision_hook = REGISTRY.register_ab_decision_hook
register_extra_tab = REGISTRY.register_extra_tab
register_snapshot_provider = REGISTRY.register_snapshot_provider
register_repo_provider = REGISTRY.register_repo_provider
register_docs_provider = REGISTRY.register_docs_provider
register_diagnostic = REGISTRY.register_diagnostic
register_error_affordance = REGISTRY.register_error_affordance
register_stack_port = REGISTRY.register_stack_port
register_stack_exe = REGISTRY.register_stack_exe
register_tool_request_handler = REGISTRY.register_tool_request_handler


def load_private_plugins(*, force: bool = False) -> bool:
    """Auto-load optional ``tools.command_center_private`` extensions when present."""
    with REGISTRY._lock:
        if REGISTRY._loaded and not force:
            return bool(REGISTRY._tools or REGISTRY._extra_tabs or REGISTRY._routes)
        REGISTRY._loaded = True

    try:
        module = importlib.import_module("tools.command_center_private")
    except ImportError:
        return False

    hook = getattr(module, "register_extensions", None)
    if callable(hook):
        hook(REGISTRY)
        return True
    return False


__all__ = [
    "ExtraTab",
    "PluginRegistry",
    "REGISTRY",
    "RouteSpec",
    "load_private_plugins",
    "register_ab_decision_hook",
    "register_ab_scorer",
    "register_ab_track_generator",
    "register_diagnostic",
    "register_docs_provider",
    "register_error_affordance",
    "register_extra_tab",
    "register_repo_provider",
    "register_route",
    "register_snapshot_provider",
    "register_stack_exe",
    "register_stack_port",
    "register_tool",
    "register_tool_request_handler",
]
