"""Standard API prices. Claude checked 2026-11-19, OpenAI checked 2026-12-12.
https://platform.claude.com/docs/en/about-claude/pricing

https://developers.openai.com/api/docs/pricing?latest-pricing-expanded=true

Integer nanodollars per token in input/output/cache-read/cache-write order.
Input excludes both cache buckets. Default writes are 5m for Claude and 30m for GPT.
"""
import re

TOKEN_FIELDS = ('input_tokens', 'output_tokens', 'cache_read_input_tokens', 'cache_creation_input_tokens')
RATES = {
    'fable-5-2': (8000, 40000, 200, 10000),
    'fable-5-1': (10000, 50000, 250, 12500),
    'fable-5': (10000, 50000, 1000, 12500),
    'opus-5-6': (4000, 20000, 200, 5000),
    'opus-5-5': (4000, 20000, 200, 5000),
    'opus-5': (5000, 25000, 500, 6250),
    'opus-4-1': (15000, 75000, 1500, 18750),
    'opus-4': (15000, 75000, 1500, 18750),
    'sonnet-5-6': (2000, 10000, 100, 2500),
    'sonnet-5-5': (2000, 10000, 100, 2500),
    'sonnet-5': (2000, 10000, 200, 2500),
    'sonnet-4-6': (3000, 15000, 300, 3750),
    'sonnet-4-5': (3000, 15000, 300, 3750),
    'sonnet-4': (3000, 15000, 300, 3750),
    'haiku-5-5': (100, 500, 10, 125),
    'haiku-4-5': (1000, 5000, 100, 1250),
}
for minor in (5, 6, 7, 8):
    RATES[f'opus-4-{minor}'] = RATES['opus-5']
for version in ('5', '5-1', '5-2'):
    RATES[f'mythos-{version}'] = RATES[f'fable-{version}']


# Exact slugs only. Reasoning effort (including Ultra) is not an API speed tier.
GPT_RATES = {
    'gpt-6.3-astra': (8000, 40000, 400, 10000),
    'gpt-6.2-astra': (8000, 40000, 400, 10000),
    'gpt-6.2-sol': (2000, 10000, 100, 2500),
    'gpt-6.1-terra': (1000, 5000, 50, 1250),
    'gpt-6.1-sol': (2000, 10000, 100, 2500),
    'gpt-6-astra': (10000, 50000, 1000, 12500),
    'gpt-6-sol': (2000, 10000, 200, 2500),
    'gpt-6-luna': (100, 500, 10, 125),
    'gpt-5.6-sol': (5000, 30000, 500, 6250),
    'gpt-5.6-terra': (2000, 12000, 200, 2500),
    'gpt-5.6-luna': (200, 1200, 20, 250),
    # No separate write price on GPT-5.5. New input is priced at the input rate.
    'gpt-5.5': (5000, 30000, 500, 5000),
}


def estimate(model, tokens, *, one_hour_writes=0, twelve_hour_writes=0, historical=False):
    gpt = GPT_RATES.get(model.removeprefix('safecode-codex-'))
    if gpt:
        # The threshold applies to one model call, never to historical sums.
        input_rate, output_rate, read_rate, write_rate = gpt
        if not historical and tokens[0] + tokens[2] + tokens[3] > 272_000:
            input_rate *= 2
            read_rate *= 2
            write_rate *= 2
            output_rate = output_rate * 3 // 2
        # Twelve-hour writes cost twice the default 30-minute rate.
        extended = min(tokens[3], twelve_hour_writes) if write_rate != input_rate else 0
        return (tokens[0]*input_rate + tokens[1]*output_rate +
                tokens[2]*read_rate + (tokens[3]+extended)*write_rate), 0
    name = re.sub(r'-\d{8}$', '', model.removeprefix('claude-').removesuffix('[1m]'))
    rates = RATES.get(name) if model.startswith('claude-') else None
    if rates is None:
        return 0, sum(tokens)
    if name == 'haiku-5-5' and not historical and tokens[0] + sum(tokens[2:]) > 100_000:
        rates = (500, 2500, 50, 625)
    total = sum(count * rate for count, rate in zip(tokens, rates))
    return total + min(tokens[3], one_hour_writes) * (2 * rates[0] - rates[3]), 0

def usage_price(model, usage):
    cache = usage.get('cache_creation') or {}
    hour = usage.get('one_hour_cache_writes', cache.get('ephemeral_1h_input_tokens', 0))
    return estimate(model, [max(0, usage.get(k, 0)) for k in TOKEN_FIELDS],
                    one_hour_writes=max(0, hour), twelve_hour_writes=max(0, usage.get('twelve_hour_cache_writes', 0)))
