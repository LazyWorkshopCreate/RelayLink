import { useState } from "react";
import { Check, Copy } from "lucide-react";
import { mappingTools, type MappingEndpoint } from "./mapping-tools";

function CopyEndpointButton({ value }: { value: string }) {
    const [copied, setCopied] = useState(false);
    return (
        <button
            type="button"
            className={`copy-button${copied ? " copied" : ""}`}
            aria-label={copied ? `已复制 ${value}` : `复制 ${value}`}
            title={copied ? "已复制" : "复制访问地址"}
            onClick={() => {
                const write = navigator.clipboard?.writeText(value);
                if (!write) return;
                void write.then(
                    () => {
                        setCopied(true);
                        window.setTimeout(() => setCopied(false), 1500);
                    },
                    () => undefined,
                );
            }}
        >
            {copied ? <Check size={13} /> : <Copy size={13} />}
        </button>
    );
}

export function MappingAddress({
    mapping,
    serverOnline,
}: {
    mapping: MappingEndpoint;
    serverOnline: boolean;
}) {
    const { localAddress } = mapping;
    if (!localAddress || !serverOnline || !mapping.enabled)
        return <span className="agent-unavailable">—</span>;
    const tools = mappingTools(mapping);
    const webUrl = tools?.kind === "web" ? tools.url : null;
    if (mapping.applicationProtocol === "http" && !webUrl)
        return <span className="agent-unavailable">—</span>;
    return (
        <div className="address-line">
            <code>
                {webUrl ? (
                    <a
                        className="agent-tool-link"
                        href={webUrl}
                        rel="noopener noreferrer"
                        target="_blank"
                    >
                        {webUrl}
                    </a>
                ) : (
                    `${(mapping.transportProtocol ?? "tcp").toUpperCase()} ${localAddress}`
                )}
            </code>
            <CopyEndpointButton value={webUrl ?? localAddress} />
            {mapping.transportProtocol === "udp" && (
                <small>单播 UDP，请用 UDP 客户端连接</small>
            )}
        </div>
    );
}
