"""Live thread privacy and transaction tests, invoked by tests/verify_community.py."""
import contextlib
import concurrent.futures
import json
import uuid
from websockets.sync.client import connect


def verify_threads(call, sql, base, owner, member, other, guild, channel, storage):
    # Both observers can see the parent. Neither starts with thread management permissions.
    for token in (member, other):
        call('POST', '/invites/community', token, {})
    user = call('GET', '/auth/whoami', member)['id']
    parent = '/channels/' + channel
    sockets = base.replace('http:', 'ws:') + '/gateway?v=9&encoding=json'

    @contextlib.contextmanager
    def identified(token):
        with connect(sockets, compression=None) as ws:
            assert json.loads(ws.recv(timeout=12))['op'] == 10
            ws.send(json.dumps({'op':2,'d':{'token':token,'capabilities':0,'presence':{'status':'online','activities':[]}}}))
            assert json.loads(ws.recv(timeout=12))['t'] == 'READY'
            assert json.loads(ws.recv(timeout=12))['t'] == 'READY_SUPPLEMENTAL'
            yield ws

    def until(ws, name, obj):
        frames = []
        while len(frames) < 60:
            frame = json.loads(ws.recv(timeout=12))
            frames.append(frame)
            if frame.get('t') == name and frame['d'].get('id') == obj:
                return frames
        raise AssertionError((name, obj))

    def never_mentions(frames, identifier):
        assert all(identifier not in json.dumps(f['d']) for f in frames), frames

    with identified(owner) as creator, identified(member) as invitee, identified(other) as observer:
        call('POST', parent+'/threads', member, {'name':'not allowed','type':11}, 403)
        private = call('POST', parent+'/threads', owner, {'name':'private test','type':12})['id']
        private_path = '/channels/'+private
        assert until(creator, 'THREAD_CREATE', private)[-1]['d']['type'] == 12
        public = call('POST', parent+'/threads', owner, {'name':'public barrier','type':11})['id']
        never_mentions(until(invitee,'THREAD_CREATE',public),private)
        never_mentions(until(observer,'THREAD_CREATE',public),private)
        page = call('GET',parent+'/threads',member)
        assert [t['id'] for t in page['threads']] == [public] and page['total_results'] == 1
        assert private not in [t['id'] for t in call('GET',parent+'/threads/search',member)['threads']]
        assert private not in call('POST',parent+'/post-data',member,{'thread_ids':[private,public]})['threads']
        call('GET',private_path+'/thread-members',member,expected=403)
        call('POST',private_path+'/thread-members/@me',member,{},403)
        call('PATCH',private_path+'/thread-members/@me/settings',member,{'muted':True},403)
        call('POST',private_path+'/thread-members/'+user,owner,{},204)
        assert until(invitee,'THREAD_CREATE',private)[-1]['d']['newly_created'] is False
        assert private in [t['id'] for t in call('GET',parent+'/threads/search?name=private',member)['threads']]
        settings = call('PATCH',private_path+'/thread-members/@me/settings',member,{'muted':True,'flags':4,'mute_config':{'selected_time_window':900,'end_time':1893456000}})
        assert settings['muted'] and settings['flags'] == 4
        until(invitee,'THREAD_MEMBER_UPDATE',private)
        listed = call('GET',private_path+'/thread-members?with_member=true',owner)
        assert [m for m in listed if m['user_id']==user][0]['member']['user']['id'] == user
        call('DELETE',private_path+'/thread-members/@me',member,expected=204)
        until(invitee,'THREAD_DELETE',private)
        call('GET',private_path+'/thread-members',member,expected=403)
        public2 = call('POST',parent+'/threads',owner,{'name':'second barrier','type':11})['id']
        never_mentions(until(observer,'THREAD_CREATE',public2),private)
        public_members = '/channels/'+public+'/thread-members'
        call('POST',public_members+'/@me',member,{},204)
        call('POST',public_members+'/@me',member,{},204)
        assert len(call('GET',public_members,owner))==2
        call('DELETE',public_members+'/'+user,other,expected=403)
        call('DELETE',public_members+'/@me',member,expected=204)
    print('PASS public/private thread visibility, join/leave/settings, three live gateway recipients')

    forum = call('POST','/guilds/'+guild+'/channels',owner,{'name':'forum','type':15,'flags':16},201)['id']
    path = '/channels/'+forum
    call('POST',path+'/tags',member,{'name':'denied'},403)
    tag = call('POST',path+'/tags',owner,{'name':'alpha'})['available_tags'][0]['id']
    tags = call('PUT',path+'/tags/'+tag,owner,{'name':'beta','moderated':True})['available_tags']
    assert tags[0]['moderated']
    assert call('GET',path+'/tags',member)==tags
    forum2 = call('POST','/guilds/'+guild+'/channels',owner,{'name':'forum-two','type':15},201)['id']
    call('DELETE','/channels/'+forum2+'/tags/'+tag,owner,expected=404)
    call('POST',path+'/threads',owner,{'name':'no tag','message':{'content':'unused'}},400)
    old_order = sql('SELECT channel_ordering FROM dbo.guilds WHERE id='+guild)
    call('POST',path+'/threads',owner,{'name':'rolled back','applied_tags':[tag],'message':{'content':'','sticker_ids':['1']}},400)
    assert sql('SELECT COUNT(*) FROM dbo.channels WHERE parent_id='+forum) == '0'
    assert sql('SELECT channel_ordering FROM dbo.guilds WHERE id='+guild) == old_order
    item = call('POST',path+'/threads',owner,{'name':'forum post','applied_tags':[tag],'message':{'content':'starter'}})
    thread = item['id']
    assert item['applied_tags']==[tag] and item['last_message_id']==thread
    search = call('GET',path+'/threads/search?name=forum&tag='+tag+'&tag_setting=match_all',member)
    assert search['total_results']==1 and search['messages'][0]['content']=='starter'
    data = call('POST',path+'/post-data',member,{'thread_ids':[thread,private]})['threads']
    assert list(data)==[thread] and data[thread]['first_message']['id']==thread
    assert data[thread]['owner']['guild_id']==guild

    def upload(message, status):
        boundary = uuid.uuid4().hex
        body = {'name':'file starter','applied_tags':[tag],'message':message}
        raw = (f'--{boundary}\r\nContent-Disposition: form-data; name="payload_json"\r\n\r\n'+json.dumps(body)+
               f'\r\n--{boundary}\r\nContent-Disposition: form-data; name="files[0]"; filename="test.txt"\r\n'+
               f'Content-Type: text/plain\r\n\r\nforum upload\r\n--{boundary}--\r\n').encode()
        return call('POST',path+'/threads',owner,raw,status,content_type='multipart/form-data; boundary='+boundary)

    uploaded = upload({'content':'attached'},200)['id']
    first = call('POST',path+'/post-data',member,{'thread_ids':[uploaded]})['threads'][uploaded]['first_message']
    attachment = first['attachments'][0]
    assert (storage/'attachments'/uploaded/attachment['id']/attachment['filename']).read_bytes()==b'forum upload'
    previous_files = {p for p in storage.rglob('*') if p.is_file()}
    # The invalid mention is rejected *after* storing the attachment but before commit.
    upload({'content':'<@'+user+'>','allowed_mentions':{'parse':[],'users':['invalid']}},400)
    assert previous_files == {p for p in storage.rglob('*') if p.is_file()}
    assert sql('SELECT COUNT(*) FROM dbo.channels WHERE parent_id='+forum)=='2'
    call('DELETE',path+'/tags/'+tag,owner)
    assert call('GET',path+'/threads/search?tag='+tag,owner)['total_results']==0
    assert sql('SELECT applied_tags FROM dbo.channels WHERE id='+thread)=='[]'
    print('PASS forum tags, parent scoping, nested message and channel-order rollback, post-data and search')

    source = call('POST',parent+'/messages',owner,{'content':'origin'})['id']
    linked = parent+'/messages/'+source+'/threads'
    with concurrent.futures.ThreadPoolExecutor() as pool:
        statuses = list(pool.map(lambda n: call('POST',linked,owner,{'name':n},expected=None),['from message A','from message B']))
    assert sorted(statuses)==[200,400], statuses
    assert sql('SELECT thread_id FROM dbo.messages WHERE id='+source)==source
    assert sql('SELECT COUNT(*) FROM dbo.messages WHERE type=21 AND channel_id='+source)=='1'
    print('PASS original-message thread linkage, starter event message, duplicate rollback')
