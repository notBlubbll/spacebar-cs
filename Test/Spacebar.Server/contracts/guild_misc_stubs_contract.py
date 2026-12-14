"""Guild misc, launch/preview lifecycles, Slack adapter and literal discord-oss 5ca66ac3 fixtures.

Run from R: after building a host with the slice mapped. disposable_host owns and deletes a
fresh SpacebarCheck<random> LocalDB instance. No caller-supplied database or origin is accepted.
"""
import argparse
import json
from pathlib import Path

from accounts_apps_extra_contract import http, register
from calls_search_contract import PROJECT, disposable_host, sql


def fixture_cases(g):
    for path in ('/promotions', '/outbound-promotions', '/users/@me/outbound-promotions/codes',
                 '/users/@me/entitlements', '/users/@me/entitlements/gifts', '/users/@me/guilds/premium/subscriptions',
                 f'/guilds/{g}/entitlements',
                 f'/guilds/{g}/role-subscriptions/group-listings', f'/guilds/{g}/role-subscriptions/trials',
                 f'/guilds/{g}/roles/{g}/connections/configuration', '/users/@me/applications/42/entitlements'):
        yield 'GET', path, [], None
    for path, result in {
        '/quests/@me': {'quests': [], 'excluded_quests': [], 'quest_enrollment_blocked_until': None, 'quest_access_suspended_until': None},
        '/quests/@me/claimed': {'quests': []},
        '/quests/decision': {'request_id': None, 'quest': None, 'creative': None, 'ad_identifiers': None, 'ad_context': None, 'response_ttl_seconds': 86400},
        '/quests/get-decisions': {'request_id': None, 'decisions': []},
        '/users/@me/program-rewards': {'rewards': []}, '/users/@me/survey': {'survey': None},
        '/users/@me/referrals/eligibility': {'referrals_remaining': 3, 'sent_user_ids': [], 'refresh_at': None, 'has_eligible_friends': False, 'recipient_status': {}, 'is_eligible_for_incentive': False, 'is_qualified_for_incentive': False, 'referral_incentive_status': 0},
        '/users/@me/custom-themes': {'custom_themes': []},
        f'/guilds/{g}/admin-server-eligibility': {'eligible_for_admin_server': False},
        f'/guilds/{g}/role-subscriptions/settings': {'guild_id': g, 'description': '', 'benefits': [], 'cover_image_asset': None, 'is_monetization_enabled': False, 'full_server_gate': False},
        '/storefront/promotions': {'promotions': []}, '/storefront/products/skus': {'products': []},
        '/collectibles-collection-sequenced-offers': {'collection_id': None, 'starts_at': None, 'ends_at': None, 'promotions': []},
        '/partner-sdk/storefront-config': {'promotional_sku_ids': [], 'promotion_end_datetime': None, 'storefronts': []},
        '/users/@me/linked-users': {'linked_users': [], 'users': []}, '/family-center/@me': {'teen_audit_log': None, 'linked_users': [], 'users': []},
        '/users/@me/virtual-currency/balance': {'balance': 1000000}, '/users/@me/virtual-currency/total-redeemed': {'total_redeemed': 0},
        f'/guilds/{g}/top-games': {'top_games': []}, f'/guilds/{g}/config-gates': {'guild_verification_role_enabled': False, 'application_identity_linked_roles_enabled': False},
        '/games/42/announcements': {'messages': [], 'channel_id': None, 'guild_id': None}, '/games/detectable/exclusions': {'executables': [], 'patterns': []},
        '/content-inventory/users/@me': {'request_id': None, 'entries': [], 'unranked_game_entries': [], 'entries_hash': 567104335, 'expired_at': None, 'refresh_stale_inbox_after_ms': None, 'refresh_token': None, 'wait_ms_until_next_fetch': 1800000},
        '/content-inventory/users/42/outbox': {'entries': []}, '/users/@me/settings-proto/3': {'settings': ''},
    }.items():
        yield 'GET', path, result, None
    yield 'PATCH', '/users/@me/settings-proto/3', {'settings': '', 'out_of_date': False}, {'settings': ''}
    for method, path in [('POST', '/users/@me/meaningfully-online'), ('PATCH', '/messages/explicit-media'),
                         ('PATCH', '/channels/42/explicit-media'), ('POST', '/gifs/select'),
                         ('POST', '/attachments/report-false-positive'), ('POST', '/attachments/sender-report-false-positive')]:
        yield method, path, b'', None


def contract(origin, datasource):
    owner, uid, _ = register(origin, 'Misc')
    outsider, other, _ = register(origin, 'Guest')
    checks = 0

    def call(method, path, body=None, token=owner, status=200):
        nonlocal checks
        observed, result = http(origin, method, path, token, body)
        assert observed == status, (method, path, status, observed, result)
        checks += 1
        return result

    g = call('POST', '/guilds', {'name': 'Guild fixture'}, status=201)['id']
    start = checks
    for method, path, expected, body in fixture_cases(g):
        result = call(method, path, body, status=204 if expected == b'' else 200)
        # JSON encoding differentiates false from 0, and [] from {}, unlike Python scalar equality.
        if expected == b'':
            assert result == b'', path
            checks += 1
            continue
        if path == '/content-inventory/users/@me' and isinstance(result, dict): result['request_id'] = None
        assert json.dumps(result, sort_keys=True) == json.dumps(expected, sort_keys=True), (path, result, expected)
    for method in ('GET', 'POST'):
        path = '/connections/github/callback/session-handoff'
        assert call(method, path, token=None, status=404) == {'code': 10020, 'message': 'Unknown session', 'request': method+' /api/v9'+path}
    print(f'PASS: {checks-start} exact cosmetic fixture status/body pairs')
    assert call('GET', '/quests/@me', token=None, status=400)['code'] == 40001
    assert call('GET', f'/guilds/{g}/role-subscriptions/settings', token=outsider, status=404)['code'] == 10007

    sql(datasource, """INSERT dbo.status_incidents(id,name,impact,status,updates,component_ids,created_at,updated_at) VALUES
        ('issue','Issue','major','identified','[]','[]',SYSUTCDATETIME(),SYSUTCDATETIME()),
        ('fixed','Fixed','major','resolved','[]','[]',SYSUTCDATETIME(),SYSUTCDATETIME()),
        ('now','Now','maintenance','in_progress','[]','[]',SYSUTCDATETIME(),SYSUTCDATETIME()),
        ('later','Later','maintenance','scheduled','[]','[]',SYSUTCDATETIME(),SYSUTCDATETIME());""")
    for path, key, selected in [('incidents/unresolved', 'incidents', 'issue'), ('scheduled-maintenances/active', 'scheduled_maintenances', 'now')]:
        result = call('GET', '/'+path+'.json', token=None)
        assert set(result) == {'page', key} and {'id', 'name', 'updated_at'} <= set(result['page']) <= {'id', 'name', 'url', 'updated_at'}
        # statusPage.ts page.url is general.frontPage, and JSON.stringify drops it when unset.
        assert 'url' not in result['page'], result['page']
        assert [i['id'] for i in result[key]] == [selected] and result[key][0]['incident_updates'] == []

    base = '/guilds/'+g
    assert call('PATCH', base+'/profile', {'tag': 'MISC'})['tag'] == 'MISC'
    call('PATCH', base+'/discovery-metadata', {'keywords': [' demo ', 'demo'], 'about': 'example'})
    assert call('GET', base+'/discovery-metadata')['keywords'] == ['demo']
    sql(datasource, "INSERT dbo.categories(id,name,localizations) VALUES(321,'test','{}')")
    for method, expected in [('PUT', [321]), ('PUT', [321]), ('DELETE', [])]:
        call(method, base+'/discovery-categories/321', status=204)
        assert call('GET', base+'/discovery-metadata')['category_ids'] == expected
    assert call('POST', base+'/members/supplemental', {'user_ids': [uid, other]}) == [
        {'user_id': uid, 'source_invite_code': None, 'join_source_type': 0, 'inviter_id': None, 'integration_type': None}]
    call('GET', base+'/prune/v2?days=7', status=204)
    assert call('POST', base+'/bulk-ban/v2', {'user_ids': [uid, other]}) == {'banned_users': [other], 'failed_users': [uid]}
    for action in ('report-raid', 'false-alarm', 'clear-mention-raid'):
        call('POST', base+'/auto-moderation/'+action, {}, status=204)

    voice = call('POST', base+'/channels', {'name': 'voice', 'type': 2}, status=201)['id']
    text = call('POST', base+'/channels', {'name': 'text'}, status=201)['id']
    saved_message = call('POST', f'/channels/{text}/messages', {'content': 'bookmark'})
    saved = call('PUT', f'/users/@me/saved-messages/{text}/{saved_message["id"]}', {})
    assert saved['save_data']['message_id'] == saved_message['id'] and saved['save_data']['channel_id'] == text, saved
    call('DELETE', f'/users/@me/saved-messages/{text}/{saved_message["id"]}', status=204)
    arbitrated = call('POST', '/dismissible-content/arbitrate', {'candidates': [{'content': 'a'}, {'content': 'a'}, {'content': 'x'*129}, {'content': 3}, {'content': None}, 'nope']})
    assert arbitrated == {'candidates': [{'content': 'a'}, {'content': 3}]}, arbitrated
    rule = {'name': 'fixture', 'event_type': 1, 'trigger_type': 1, 'trigger_metadata': {'keyword_filter': ['example']}, 'actions': [{'type': 1}]}
    assert call('POST', base+'/auto-moderation/rules/validate', rule)['name'] == 'fixture'
    assert call('GET', base+'/auto-moderation/rules') == []
    call('POST', base+'/auto-moderation/alert-action', {'channel_id': text, 'message_id': '42', 'alert_action_type': 1}, status=404)
    hook = call('POST', f'/channels/{text}/webhooks', {'name': 'Fixture hook'})
    slack = f"/webhooks/{hook['id']}/{hook['token']}/slack"
    result = call('POST', slack+'?wait=true', {'payload': json.dumps({'text': '<!here> &amp; <https://example.org|doc>',
                       'attachments': [{'color': 'good', 'pretext': 'first', 'text': 'second'}]})}, token=None)
    assert result['content'] == '@here & [doc](https://example.org)' and result['embeds'][0]['description'] == 'first\nsecond'
    assert result['embeds'][0]['color'] == 0x2eb886
    call('POST', slack, {'text': 'second'}, token=None, status=204)
    # MANAGE_WEBHOOKS is elevated: managing a guild webhook asserts MFA when the guild enforces it.
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=1 WHERE id={g}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={uid};")
    refused = call('GET', f"/webhooks/{hook['id']}", status=403)
    assert refused['code'] == 60003, refused
    sql(datasource, f"UPDATE dbo.users SET mfa_enabled=1 WHERE id={uid};")
    assert call('GET', f"/webhooks/{hook['id']}")['id'] == hook['id']
    sql(datasource, f"UPDATE dbo.guilds SET mfa_level=0 WHERE id={g}; UPDATE dbo.users SET mfa_enabled=0 WHERE id={uid};")
    checks += 1

    stream = f'/streams/guild:{g}:{voice}:{uid}'
    call('POST', stream+'/notify', status=204)
    call('GET', stream+'/preview', status=404)
    sql(datasource, f"INSERT dbo.streams(id,owner_id,channel_id,endpoint) VALUES(42,{uid},{voice},'fixture')")
    thumbnail = {'thumbnail': 'data:image/png;base64,QQ=='}
    call('POST', stream+'/preview', thumbnail, token=outsider, status=403)
    call('POST', stream+'/preview', {'thumbnail': 'bad'}, status=400)
    call('POST', stream+'/preview', thumbnail, status=204)
    assert call('GET', stream+'/preview') == {'url': thumbnail['thumbnail']}
    call('GET', stream+'/preview', token=outsider, status=404)

    app = call('POST', '/applications', {'name': 'Fixture Activity'})['id']
    sql(datasource, f'UPDATE dbo.applications SET flags=131072 WHERE id={app}; INSERT dbo.embedded_activities(application_id) VALUES({app});')
    assert [x['application_id'] for x in call('GET', '/activities/shelf')['activities']] == [app]
    assert call('GET', '/activities/shelf', token=outsider) == {'activities': [], 'applications': [], 'assets': {}}
    launch = f'/activities/{voice}/{app}'
    assert call('POST', launch, {}, status=400)['code'] == 40032
    sql(datasource, f"INSERT dbo.voice_states(id,guild_id,channel_id,user_id,session_id,deaf,mute,self_deaf,self_mute,self_video,suppress) VALUES(42,{g},{voice},{uid},'fixture-session',0,0,0,0,0,0)")
    data = call('POST', launch, {})
    instance = data['composite_instance_id']
    join = f'/activities/applications/{app}/activity-instances/{instance}/join'
    leave = f"/applications/{app}/activities/{data['location']['id']}/instances/{instance}/leave"
    call('POST', leave, {'session_id': 'stale-session'}, status=204)
    assert [p['user_id'] for p in call('POST', join, {})['participants']] == [uid]
    call('POST', leave, {}, status=204)
    call('POST', join, {}, status=404)
    print(f'PASS: {checks} total HTTP observations on one disposable LocalDB host')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dll', type=Path, default=PROJECT/'bin/Debug/net11.0/Spacebar.Server.dll')
    with disposable_host(parser.parse_args().dll.absolute()) as args:
        contract(*args)
